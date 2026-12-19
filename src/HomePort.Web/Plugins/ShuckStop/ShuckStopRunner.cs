using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Mail;

namespace HomePort.Web.Plugins.ShuckStop;

/// <summary>One deal from the feed, as HomePort understood it.</summary>
internal sealed record ShuckStopDeal(string Id, string Title, string Family, int CapacityTb, decimal? Price, string? Currency, string? Retailer, string? Url);

/// <summary>What a run found: null <see cref="Problem"/> when it ran.</summary>
internal sealed record ShuckStopRun(string? Problem, int Deals, IReadOnlyList<ShuckStopDeal> Matches, int NewMatches, int Queued)
{
    public bool Ran => Problem is null;
}

/// <summary>
/// One run of the ShuckStop plugin: reads the deal feed (one GET of at most 1 MB through <see cref="PluginNetwork"/>'s
/// rules), keeps the deals on the drive families and capacities the settings watch, and emails the ones not sent
/// before to the configured addresses (one plain-text email each, through the mail outbox). Everything in the feed is
/// treated as untrusted text: titles are cut and cleaned, and only http(s) links are kept.
/// </summary>
internal sealed partial class ShuckStopRunner(PluginHttp http, HomePortDb db, PluginRuns runs, TimeProvider time, Mailer mailer, MailOutbox outbox, ILogger<ShuckStopRunner> logger)
{
    public const string RunName = "shuckstop";
    public const int MaxDeals = 1000;

    public async Task<ShuckStopRun> RunAsync(CancellationToken cancellationToken)
    {
        using var run = runs.TryStart(RunName);
        if (run is null)
        {
            return Failed("A run is going on already");
        }

        var settings = await ShuckStopSettings.ReadAsync(new SettingsStore(db, time), cancellationToken);
        if (!settings.Enabled)
        {
            return Failed("The ShuckStop plugin is off");
        }

        if (!PluginNetwork.IsUsableUrl(settings.FeedUrl, out var feed))
        {
            return Failed("Set the deal feed's address (http:// or https://) first");
        }

        List<ShuckStopDeal> deals;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, feed);
            request.Headers.Accept.ParseAdd("application/json");
            var answer = await CappedResponse.SendAsync(http.Client, request, PluginHttp.MaxBodyBytes, cancellationToken);
            if (!answer.IsSuccess || answer.Body is null)
            {
                return Failed(answer.IsSuccess
                    ? "The deal feed's answer was too big or cut off"
                    : string.Create(CultureInfo.InvariantCulture, $"The deal feed answered HTTP {(int)answer.Status}"));
            }

            deals = Parse(answer.Body);
        }
        catch (HttpRequestException exception)
        {
            return Failed($"The deal feed couldn't be read: {HealthChecks.HealthChecksRunner.Describe(exception).ToLowerInvariant()}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed("The deal feed didn't answer in time");
        }
        catch (JsonException)
        {
            return Failed("The deal feed isn't JSON HomePort understands");
        }

        // A feed can list a deal twice; each goes in an email once.
        var matches = deals.Where(deal => settings.Watches(deal.Family) && settings.Watches(deal.CapacityTb)).DistinctBy(deal => deal.Id, StringComparer.Ordinal).ToList();
        var recipients = settings.EmailList().Where(MailAddresses.IsUsable).Select(ShuckStopSent.KeyOf).Distinct(StringComparer.Ordinal).ToList();
        var sent = await ShuckStopSent.PruneAsync(db, time, recipients, deals.Select(deal => deal.Id).ToHashSet(StringComparer.Ordinal), cancellationToken);
        var fresh = matches.Where(deal => recipients.Count == 0 || recipients.Any(to => !sent.Has(to, deal.Id))).ToList();
        var queued = 0;
        if (fresh.Count > 0 && recipients.Count > 0 && (await mailer.GetSettingsAsync(cancellationToken)).IsConfigured)
        {
            foreach (var to in recipients)
            {
                var due = fresh.Where(deal => !sent.Has(to, deal.Id)).ToList();
                if (due.Count == 0)
                {
                    continue;
                }

                // Marked sent only once the server took the email, so a failed delivery is tried again next run.
                if (outbox.TryQueue((services, ct) => DeliverAsync(services, to, due, ct)))
                {
                    queued++;
                }
            }
        }

        LogRan(logger, deals.Count, matches.Count, fresh.Count, queued);
        return new ShuckStopRun(null, deals.Count, matches, fresh.Count, queued);
    }

    /// <summary>
    /// Sends one recipient's email and, when the mail server took it, remembers those deals as sent to them. Deals an
    /// earlier email already delivered (one queued by an earlier run, waiting behind a slow mail server) are left out,
    /// and nothing is sent when none are left; the outbox runs one email at a time, so that earlier one has recorded.
    /// </summary>
    private static async Task DeliverAsync(IServiceProvider services, string to, IReadOnlyList<ShuckStopDeal> deals, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var recipient = ShuckStopSent.KeyOf(to);
        var sent = await ShuckStopSent.ReadAsync(new SettingsStore(db, time), cancellationToken);
        var due = deals.Where(deal => !sent.Has(recipient, deal.Id)).ToList();
        if (due.Count == 0)
        {
            return;
        }

        try
        {
            await services.GetRequiredService<Mailer>().SendAsync(Email(to, due), cancellationToken);
        }
        catch (MailException exception)
        {
            db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, Action = "shuckstop.email-error", Detail = exception.Message });
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        await ShuckStopSent.RecordAsync(db, time, recipient, due.Select(deal => deal.Id), cancellationToken);
    }

    private static ShuckStopRun Failed(string problem) => new(problem, 0, [], 0, 0);

    /// <summary>A JSON list of deals, or an object with one under <c>deals</c>. Deals HomePort can't place are skipped.</summary>
    internal static List<ShuckStopDeal> Parse(byte[] json)
    {
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 16 });
        var list = root as JsonArray ?? (root as JsonObject)?["deals"] as JsonArray ?? [];
        var deals = new List<ShuckStopDeal>();
        foreach (var entry in list.OfType<JsonObject>().Take(MaxDeals))
        {
            var title = Clean(Text(entry["title"]) ?? Text(entry["name"]), 200);
            var family = Family(Text(entry["family"]) ?? Text(entry["model"]) ?? title);
            var capacity = Capacity(entry["capacityTb"] ?? entry["capacity"]);
            if (family is null || capacity is null || title is null)
            {
                continue;
            }

            var url = Text(entry["url"]);
            var price = entry["price"] is JsonValue value && decimal.TryParse(value.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? amount : (decimal?)null;
            var id = Clean(Text(entry["id"]), 100) ?? string.Create(CultureInfo.InvariantCulture, $"{family}-{capacity}-{price}-{Clean(url, 300)}");
            deals.Add(new ShuckStopDeal(id, title, family, capacity.Value, price, Clean(Text(entry["currency"]), 8), Clean(Text(entry["retailer"]), 60),
                PluginNetwork.IsUsableUrl(url, out var link) ? link.AbsoluteUri : null));
        }

        return deals;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value ? value.ToString() : null;

    private static string? Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var c in text.Trim())
        {
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        var cleaned = builder.ToString().Trim();
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }

    /// <summary><c>easystore</c>, <c>my-book</c> or <c>elements</c> from a family, model or title.</summary>
    internal static string? Family(string? text)
    {
        var squeezed = new string((text ?? string.Empty).ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        return squeezed.Contains("easystore", StringComparison.Ordinal) ? "easystore"
            : squeezed.Contains("mybook", StringComparison.Ordinal) ? "my-book"
            : squeezed.Contains("elements", StringComparison.Ordinal) ? "elements"
            : null;
    }

    /// <summary>A capacity HomePort watches, from <c>14</c> or <c>"14TB"</c>.</summary>
    internal static int? Capacity(JsonNode? node)
    {
        var digits = new string((Text(node) ?? string.Empty).TakeWhile(c => char.IsAsciiDigit(c) || c == ' ').Where(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var tb) && ShuckStopSettings.Capacities.Contains(tb) ? tb : null;
    }

    private static OutgoingMail Email(string to, List<ShuckStopDeal> deals)
    {
        var body = new StringBuilder();
        body.AppendLine(deals.Count == 1 ? "A new deal on a drive you watch:" : "New deals on drives you watch:").AppendLine();
        foreach (var deal in deals)
        {
            body.Append("- ").Append(deal.Title);
            body.Append(CultureInfo.InvariantCulture, $" ({deal.CapacityTb} TB)");
            if (deal.Price is { } price)
            {
                body.Append(CultureInfo.InvariantCulture, $", {price:0.00}{(deal.Currency is null ? string.Empty : " " + deal.Currency)}");
            }

            if (deal.Retailer is not null)
            {
                body.Append(" at ").Append(deal.Retailer);
            }

            body.AppendLine();
            if (deal.Url is not null)
            {
                body.Append("  ").AppendLine(deal.Url);
            }
        }

        body.AppendLine().Append("You get this because an admin of your HomePort put you on the ShuckStop list.");
        var subject = deals.Count == 1 ? "ShuckStop: a new drive deal" : string.Create(CultureInfo.InvariantCulture, $"ShuckStop: {deals.Count} new drive deals");
        return new OutgoingMail(to, subject, body.ToString());
    }

    [LoggerMessage(EventId = 5310, Level = LogLevel.Information, Message = "ShuckStop: {Deals} deal(s), {Matches} watched, {Fresh} new, {Queued} email(s) queued")]
    private static partial void LogRan(ILogger logger, int deals, int matches, int fresh, int queued);
}
