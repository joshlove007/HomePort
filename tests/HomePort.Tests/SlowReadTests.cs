using System.Data.Common;
using System.Net;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// Every page while database reads really wait (another write, a busy disk). SQLite mostly answers without waiting, so a
/// page that shows itself before it has what it needs works nearly always, and now and then is an error page.
/// </summary>
public sealed class SlowReadTests : IDisposable
{
    private readonly HomePortFactory _factory = new()
    {
        ConfigureServices = services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(new WaitingReads())),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Pages_wait_for_what_they_show()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("slow-admin", GroupLevels.Admin));
        using var guest = _factory.CreateClient();
        var failed = new List<string>();
        foreach (var (client, path) in AdminNav.Items.Select(item => item.Href.Split('?', '#')[0])
                     .Concat(["/", "/account", "/account/security", "/account/sessions", "/account/preferences", "/not-here"]).Distinct().Select(path => (admin, path))
                     .Concat([(guest, "/"), (guest, "/signin"), (guest, "/signin/recover")]))
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            if (response.StatusCode == HttpStatusCode.InternalServerError)
            {
                failed.Add($"{path} {(client == guest ? "signed out" : "as an Admin")}");
            }
        }

        // Which of our own code was waiting says where to look.
        var where = _factory.Logs.Entries.SelectMany(entry => entry.Message.Split('\n'))
            .Where(line => line.Contains("Exception:", StringComparison.Ordinal) || line.Contains("at HomePort.", StringComparison.Ordinal))
            .Select(line => line.Trim()).Distinct().Take(20);
        Assert.True(failed.Count == 0, string.Join(", ", failed) + "\n" + string.Join('\n', where));
    }

    private sealed class WaitingReads : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await Task.Delay(1, cancellationToken);
            return result;
        }
    }
}
