using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Announcements;

/// <summary>
/// <c>/api/admin/v1/announcements</c>: read with <c>read</c>; written with <c>config:apply</c> by Admins only, through
/// <see cref="AnnouncementRules"/> as <i>Admin &gt; Announcements</i> writes them, audited with the call's Via. A public
/// announcement shows on the sign-in page to anyone, so writing one is High risk for a token.
/// </summary>
internal static class AnnouncementsApiEndpoints
{
    /// <summary>An announcement; <c>dismissed</c> is how many people closed it, and the ETag leaves it out.</summary>
    internal sealed record AnnouncementView(
        int Id, string Title, string Text, string Severity, DateTime? Starts, DateTime? Ends, IReadOnlyList<int> Groups,
        bool Public, bool Dismissible, DateTime Created, DateTime Updated, int Dismissed)
    {
        [JsonIgnore]
        public string ETag => ETags.For(this with { Dismissed = 0 });

        public static AnnouncementView From(Announcement a, int dismissed) => new(
            a.Id, a.Title, a.Text, a.Severity.ToString().ToLowerInvariant(), a.Starts, a.Ends, a.GroupIds, a.Public, a.Dismissible,
            a.Created, a.Updated, dismissed);
    }

    internal sealed record AnnouncementList(IReadOnlyList<AnnouncementView> Items);

    /// <summary>The body of <c>POST</c> and <c>PATCH</c>; a field left out stays as it is (or as a new one starts).</summary>
    internal sealed class AnnouncementBody
    {
        public string? Title { get; set; }

        public string? Text { get; set; }

        public string? Severity { get; set; }

        [JsonConverter(typeof(AnnouncementDateConverter))]
        public DateTimeOffset? Starts { get; set; }

        [JsonConverter(typeof(AnnouncementDateConverter))]
        public DateTimeOffset? Ends { get; set; }

        public List<JsonElement>? Groups { get; set; }

        public bool? Public { get; set; }

        public bool? Dismissible { get; set; }

        public bool? ShowAgain { get; set; }
    }

    private const string HighRefusal = "A public announcement shows on the sign-in page to anyone, so writing one is High risk: it needs a token with admin:high, or a person on the Announcements page.";

    public static void MapAnnouncementsAdminApi(this RouteGroupBuilder api)
    {
        var announcements = api.MapGroup("/announcements").WithTags("Announcements");

        announcements.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("announcements.list")
            .WithSummary("Every announcement, newest first")
            .Produces<AnnouncementList>();

        announcements.MapGet("/{id:int}", GetAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("announcements.get")
            .WithSummary("One announcement, with its ETag")
            .Produces<AnnouncementView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        announcements.MapPost("/", CreateAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, GroupLevels.Admin)
            .WithIdempotency()
            .WithName("announcements.create")
            .WithSummary("Add an announcement; a public one is High risk")
            .Accepts<AnnouncementBody>("application/json")
            .Produces<AnnouncementView>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        announcements.MapPatch("/{id:int}", PatchAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, GroupLevels.Admin)
            .WithName("announcements.update")
            .WithSummary("Change the fields the body gives; takes If-Match. A public one is High risk")
            .Accepts<AnnouncementBody>("application/json")
            .Produces<AnnouncementView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        announcements.MapDelete("/{id:int}", DeleteAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, GroupLevels.Admin)
            .WithName("announcements.delete")
            .WithSummary("Delete an announcement; takes If-Match")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
    }

    private static async Task<IResult> ListAsync(AdminCall call, CancellationToken cancellationToken) =>
        TypedResults.Ok(new AnnouncementList([.. (await AnnouncementRules.ListAsync(call.Db, cancellationToken)).Select(a => AnnouncementView.From(a.Announcement, a.Dismissed))]));

    private static async Task<IResult> GetAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        await ViewAsync(call, id, cancellationToken) is { } view ? ETags.With(TypedResults.Ok(view), view.ETag) : NotFound.ToProblem();

    private static async Task<IResult> CreateAsync(AdminCall call, HttpRequest request, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<AnnouncementBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        var draft = new AnnouncementDraft();
        if (await ApplyAsync(call.Db, body, sent, draft, cancellationToken) is { } invalid)
        {
            return invalid;
        }

        var id = 0;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (draft.Public && call.HighRisk("Writing a public announcement", HighRefusal) is { } high)
            {
                return high;
            }

            (id, var refused) = await SaveAsync(call, null, draft, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = (await ViewAsync(call, id, cancellationToken))!;
        return ETags.With(TypedResults.Created($"{AdminApiEndpoints.BasePath}/announcements/{id}", view), view.ETag);
    }

    private static async Task<IResult> PatchAsync(
        AdminCall call, int id, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<AnnouncementBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        IResult? invalid = null;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await ViewAsync(call, id, cancellationToken) is not { } current)
            {
                return NotFound;
            }

            if (ETags.Mismatch(current.ETag, ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            var existing = await call.Db.Announcements.AsNoTracking().FirstAsync(a => a.Id == id, cancellationToken);
            var draft = AnnouncementDraft.From(existing);
            if ((invalid = await ApplyAsync(call.Db, body, sent, draft, cancellationToken)) is not null)
            {
                return Unusable;
            }

            // Any change that leaves it public changes what anyone sees on the sign-in page; taking it off is Normal.
            if (draft.Public && call.HighRisk("Writing a public announcement", HighRefusal) is { } high)
            {
                return high;
            }

            return (await SaveAsync(call, id, draft, cancellationToken)).Error;
        }, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = (await ViewAsync(call, id, cancellationToken))!;
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> DeleteAsync(AdminCall call, int id, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await ViewAsync(call, id, cancellationToken) is not { } current)
            {
                return NotFound;
            }

            if (ETags.Mismatch(current.ETag, ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            var lastBefore = await AdminAudit.LastIdAsync(call.Db, cancellationToken);
            if (await AnnouncementRules.DeleteAsync(call.Db, call.Caller, call.Time, id, cancellationToken) is { } refused)
            {
                return refused;
            }

            await AdminAudit.StampViaAsync(call, lastBefore, cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToProblem() ?? TypedResults.NoContent();
    }

    /// <summary><see cref="AnnouncementRules.SaveAsync"/>, its audit entry given this call's Via.</summary>
    private static async Task<(int Id, AdminError? Error)> SaveAsync(AdminCall call, int? id, AnnouncementDraft draft, CancellationToken cancellationToken)
    {
        var lastBefore = await AdminAudit.LastIdAsync(call.Db, cancellationToken);
        var (saved, refused) = await AnnouncementRules.SaveAsync(call.Db, call.Caller, call.Time, id, draft, cancellationToken);
        if (refused is null)
        {
            await AdminAudit.StampViaAsync(call, lastBefore, cancellationToken);
        }

        return (saved, refused);
    }

    /// <summary>Puts the fields <paramref name="body"/> gives into <paramref name="draft"/>, or answers why it can't.</summary>
    private static async Task<IResult?> ApplyAsync(HomePortDb db, AnnouncementBody body, HashSet<string> sent, AnnouncementDraft draft, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (sent.Contains("title"))
        {
            draft.Title = body.Title ?? string.Empty;
        }

        if (sent.Contains("text"))
        {
            draft.Text = body.Text ?? string.Empty;
        }

        if (sent.Contains("severity"))
        {
            if (body.Severity is { } severity && !int.TryParse(severity, out _) && Enum.TryParse<AnnouncementSeverity>(severity, ignoreCase: true, out var parsed))
            {
                draft.Severity = parsed;
            }
            else
            {
                errors["severity"] = ["severity is info, warning or critical."];
            }
        }

        if (sent.Contains("starts"))
        {
            draft.Starts = body.Starts?.UtcDateTime;
        }

        if (sent.Contains("ends"))
        {
            draft.Ends = body.Ends?.UtcDateTime;
        }

        if (sent.Contains("groups"))
        {
            var groups = await db.Groups.AsNoTracking().Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken);
            var ids = (body.Groups ?? []).Select(element => element.ValueKind switch
            {
                JsonValueKind.Number when element.TryGetInt32(out var number) => number,
                JsonValueKind.String => groups.Where(g => UserRules.SameIdentifier(g.Name, element.GetString()!.Trim())).Select(g => (int?)g.Id).FirstOrDefault(),
                _ => null,
            }).ToList();
            if (ids.Any(id => id is null))
            {
                errors["groups"] = ["groups lists groups by level or name; leave it empty for everyone signed in."];
            }
            else
            {
                draft.GroupIds = [.. ids.Select(id => id!.Value)];
            }
        }

        foreach (var (field, value, set) in new (string, bool?, Action<bool>)[]
        {
            ("public", body.Public, value => draft.Public = value),
            ("dismissible", body.Dismissible, value => draft.Dismissible = value),
            ("showAgain", body.ShowAgain, value => draft.ShowAgain = value),
        })
        {
            if (!sent.Contains(field))
            {
                continue;
            }

            if (value is { } flag)
            {
                set(flag);
            }
            else
            {
                errors[field] = [$"{field} is true or false."];
            }
        }

        return errors.Count > 0 ? ApiBody.Invalid("Some fields can't be used; see errors.", errors) : null;
    }

    private static async Task<AnnouncementView?> ViewAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (await call.Db.Announcements.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } announcement)
        {
            return null;
        }

        var dismissed = await call.Db.AnnouncementDismissals.CountAsync(d => d.AnnouncementId == id, cancellationToken);
        return AnnouncementView.From(announcement, dismissed);
    }

    /// <summary>Stops the change when a field can't be used; the answer lists them.</summary>
    private static readonly AdminError Unusable = new(StatusCodes.Status422UnprocessableEntity, "Some fields can't be used; see errors.");

    private static readonly AdminError NotFound = new(StatusCodes.Status404NotFound, "There's no announcement with that id.", Code: "announcement.not-found");

    /// <summary>ISO 8601 dates must say which offset they mean, not silently use the server's timezone.</summary>
    internal sealed class AnnouncementDateConverter : JsonConverter<DateTimeOffset?>
    {
        public override bool HandleNull => true;

        public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var date))
            {
                var text = reader.GetString()!;
                if (text.EndsWith('Z') || text.Length >= 6 && (text[^6] == '+' || text[^6] == '-') && text[^3] == ':')
                {
                    return date;
                }
            }

            throw new JsonException("Announcement times need an ISO 8601 offset (Z or +hh:mm / -hh:mm).");
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
        {
            if (value is { } date)
            {
                writer.WriteStringValue(date);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }
}
