using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.Plans;

/// <summary>
/// What a plan's step does. Each is one of the admin API's own writes, run by the same code
/// (docs/admin-api.md "Plans"): tabs, categories, the gate, and HomePort's address and network settings.
/// </summary>
internal static class PlanOps
{
    public const string TabCreate = "tab.create";
    public const string TabUpdate = "tab.update";
    public const string TabDelete = "tab.delete";
    public const string TabOrder = "tab.order";
    public const string CategoryCreate = "category.create";
    public const string CategoryUpdate = "category.update";
    public const string CategoryDelete = "category.delete";
    public const string CategoryOrder = "category.order";
    public const string GateAppUpdate = "gate.app.update";
    public const string GateAppDelete = "gate.app.delete";
    public const string GateImport = "gate.import";

    /// <summary>
    /// Tries new address and network settings, which undo themselves unless an Admin keeps them. Always the plan's only step:
    /// the undo would leave what the others did.
    /// </summary>
    public const string AddressUpdate = "address.update";

    public static readonly IReadOnlyList<string> All =
        [TabCreate, TabUpdate, TabDelete, TabOrder, CategoryCreate, CategoryUpdate, CategoryDelete, CategoryOrder, GateAppUpdate, GateAppDelete, GateImport, AddressUpdate];

    /// <summary>Steps that name an existing item by <c>id</c>.</summary>
    public static bool HasId(string op) => op is TabUpdate or TabDelete or CategoryUpdate or CategoryDelete or GateAppUpdate or GateAppDelete;

    /// <summary>Steps that need a <c>body</c>: all but deletes.</summary>
    public static bool HasBody(string op) => op is not (TabDelete or CategoryDelete or GateAppDelete);

    public static bool IsGate(string op) => op is GateAppUpdate or GateAppDelete or GateImport;
}

/// <summary>A step as an agent sends it in <c>POST /plans</c>.</summary>
internal sealed class PlanStepRequest
{
    /// <summary>One of <see cref="PlanOps.All"/>.</summary>
    public string? Op { get; set; }

    /// <summary>The item's id for an update or delete (a tab's, a category's row id, a gated app's).</summary>
    public int? Id { get; set; }

    /// <summary>For <c>tab.create</c> and <c>tab.update</c>: the tab's category by name, so it can be one an earlier step adds.</summary>
    public string? Category { get; set; }

    /// <summary>What the direct endpoint takes: the fields to set, <c>{ "ids": [...] }</c> for an order, the import file for <c>gate.import</c>.</summary>
    public JsonElement? Body { get; set; }

    /// <summary>Optional: the ETag the agent read. The step is refused when the item changed since.</summary>
    public string? IfMatch { get; set; }
}

/// <summary>The body of <c>POST /plans</c>. There's no hash field: HomePort works it out.</summary>
internal sealed class PlanRequest
{
    /// <summary>The agent's own words about the plan. Shown to the approving Admin as untrusted text, never acted on.</summary>
    public string? Note { get; set; }

    /// <summary>The maker's own id for the plan, to find it again (<c>GET /plans?clientRef=</c>); unique per token.</summary>
    public string? ClientRef { get; set; }

    public List<PlanStepRequest>? Steps { get; set; }
}

/// <summary>
/// A step as a plan keeps it: what to do and the precondition it was planned against (<see cref="Precondition"/>: the
/// item's ETag then, or <c>absent</c> for a create), what it left behind then (<see cref="Outcome"/>,
/// <see cref="PlanSnapshots.Outcome"/>), and the risk HomePort found.
/// </summary>
internal sealed record PlanStep(
    string Op, int? Id, string? Category, JsonElement? Body, string Precondition, string Risk, IReadOnlyList<string> Reasons, string? Outcome = null)
{
    /// <summary>For <c>address.update</c>: what HomePort warned about when the plan was made. Approving accepts exactly these.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }

    /// <summary>The body as JSON text (a <c>gate.import</c> step's import file).</summary>
    [JsonIgnore]
    public string BodyText => Body is { } body ? body.GetRawText() : "{}";
}

/// <summary>
/// What <see cref="Data.AgentPlan.Operations"/> holds. The plan's hash is the SHA-256 of exactly this text as stored, so
/// an approval is for these steps and nothing else; HomePort works it out and never takes one from the client.
/// </summary>
/// <param name="Owner">The owner a token limited to one owner made it for (<c>rigging</c>); its steps are limited the same way when applied.</param>
internal sealed record PlanDocument(string Format, string? Owner, string? Note, IReadOnlyList<PlanStep> Steps)
{
    public const string CurrentFormat = "homeport-plan/1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    public static PlanDocument? Parse(string? text)
    {
        try
        {
            return text is null ? null : JsonSerializer.Deserialize<PlanDocument>(text, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Lower-case hex SHA-256 of <paramref name="operations"/>, as stored.</summary>
    public static string Hash(string operations) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operations)));
}
