using System.Data.Common;
using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Bookmarks;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage.Widgets.CustomHtml;
using HomePort.Web.Plugins.Speedtest;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// Every page while database reads really wait (another write, a busy disk). SQLite mostly answers without waiting, so a
/// page that shows itself before it has what it needs works nearly always, and now and then is an error page or half empty.
/// </summary>
public sealed partial class SlowReadTests : IDisposable
{
    private static readonly string[] Views = ["/homepage", "/bookmarks", "/plugins/speedtest"];

    private static readonly string[] Widgets = ["welcome", "customhtml01", "customhtml02"];

    private readonly WaitingReads _reads = new();

    private readonly HomePortFactory _factory;

    public SlowReadTests() => _factory = new HomePortFactory
    {
        ConfigureServices = services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(_reads)),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Pages_wait_for_what_they_show()
    {
        // The portal page shows every view of its own at once, next to each other.
        await _factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(BookmarksSettings.Section, new BookmarksSettings { PluginEnabled = true }, Ct);
            await settings.SaveAsync(SpeedtestSettings.Section, new SpeedtestSettings { Enabled = true }, Ct);
            db.Tabs.AddRange(Views.Select((url, order) =>
                new Tab { Name = url[1..], Type = TabType.Internal, Url = url, Enabled = true, IsDefault = order == 0, Order = order, GroupId = GroupLevels.Guest }));
            for (var block = 1; block <= 2; block++)
            {
                await settings.SaveAsync(CustomHtmlSettings.SectionFor(block), new CustomHtmlSettings { Html = "<p>Hello</p>" }, Ct);
            }

            db.HomepageItems.AddRange(Widgets.Select((type, order) =>
                new HomepageItem { Type = type, Enabled = true, Order = order, RequiredGroupId = GroupLevels.Guest }));
            await db.SaveChangesAsync(Ct);
        });

        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("slow-admin", GroupLevels.Admin));
        using var guest = _factory.CreateClient();
        var failed = new List<string>();
        foreach (var (client, path) in AdminNav.Items.Select(item => item.Href.Split('?', '#')[0])
                     .Concat(["/", "/account", "/account/security", "/account/sessions", "/account/preferences", "/plugins/speedtest", "/not-here"]).Distinct().Select(path => (admin, path))
                     .Concat([(guest, "/"), (guest, "/signin"), (guest, "/signin/recover"), (guest, "/signin/register"), (guest, "/signin/invite")]))
        {
            // The same page with nothing to wait for says what has to be on it.
            _reads.Wait = false;
            var expected = Words(await TextAsync(client, path));
            _reads.Wait = true;
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            var missing = expected.Except(Words(await response.Content.ReadAsStringAsync(Ct))).ToList();
            var page = $"{path} {(client == guest ? "signed out" : "as an Admin")}";
            if (response.StatusCode == HttpStatusCode.InternalServerError)
            {
                failed.Add(page);
            }
            else if (missing.Count > 0 || expected.Count == 0)
            {
                failed.Add($"{page} misses: {string.Join(' ', missing.Take(15))}");
            }
        }

        // Which of our own code was waiting says where to look.
        var where = _factory.Logs.Entries.SelectMany(entry => entry.Message.Split('\n'))
            .Where(line => line.Contains("Exception:", StringComparison.Ordinal) || line.Contains("at HomePort.", StringComparison.Ordinal))
            .Select(line => line.Trim()).Distinct().Take(20);
        Assert.True(failed.Count == 0, string.Join(", ", failed) + "\n" + string.Join('\n', where));
    }

    private static async Task<string> TextAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    // What somebody can read on the page. Not numbers: times and counts may differ from one request to the next.
    private static HashSet<string> Words(string html) =>
        [.. Word().Matches(WebUtility.HtmlDecode(NotText().Replace(html, " "))).Select(match => match.Value)];

    [GeneratedRegex("<(head|script|style)\\b.*?</\\1>|<!--.*?-->|<[^>]*>", RegexOptions.Singleline)]
    private static partial Regex NotText();

    [GeneratedRegex("\\p{L}{2,}")]
    private static partial Regex Word();

    private sealed class WaitingReads : DbCommandInterceptor
    {
        public bool Wait { get; set; } = true;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Wait)
            {
                await Task.Delay(1, cancellationToken);
            }

            return result;
        }
    }
}
