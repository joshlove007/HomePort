using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin;

/// <summary>
/// Through what an admin change came in, stamped into its audit entry (<see cref="AuditEntry.Via"/>): an admin page,
/// the admin API (with a token or a session), MCP, the <c>admin</c> command, the setup token, or (later) a plan.
/// </summary>
/// <param name="Kind">One of the constants below.</param>
/// <param name="TokenId">The API token the change was made with (<see cref="Api"/> and <see cref="Mcp"/>).</param>
/// <param name="TokenName">That token's name ("Claude Code on my-pc for alex"), for messages; not stored.</param>
/// <param name="PlanId">The plan the change belongs to (<see cref="Plan"/>).</param>
internal sealed record AdminVia(string Kind, int? TokenId = null, string? TokenName = null, string? PlanId = null)
{
    public const string Ui = "ui";
    public const string Api = "api";
    public const string Mcp = "mcp";
    public const string Cli = "cli";
    public const string Setup = "setup";
    public const string Plan = "plan";

    public static AdminVia Page { get; } = new(Ui);

    public static AdminVia CommandLine { get; } = new(Cli);

    public static AdminVia SetupToken { get; } = new(Setup);

    /// <summary>A call to <c>/api/admin/v1</c> (or MCP, <paramref name="kind"/> <see cref="Mcp"/>) with API token <paramref name="id"/>.</summary>
    public static AdminVia Token(int id, string name, string kind = Api) => new(kind, id, name);

    /// <summary>What <see cref="AuditEntry.Via"/> holds: <c>ui</c>, <c>cli</c>, <c>api</c> (a session), <c>api:12</c>, <c>plan:pl_7QK2M9</c>.</summary>
    public string Stamp =>
        PlanId is not null ? $"{Plan}:{PlanId}"
        : TokenId is { } id ? $"{Kind}:{id.ToString(CultureInfo.InvariantCulture)}"
        : Kind;
}

/// <summary>
/// Who is asking, and through what, for an admin change: built once per request, page action or command and handed to
/// the area's <c>*Admin</c> class, the one place the change happens. Pages, <c>/api/admin/v1</c>, the CLI and (later)
/// MCP and plans all build one; the <c>*Admin</c> method checks, writes and audits with it
/// (<see cref="AdminAudit.Add(AdminCall, string, string)"/>). See docs/admin-api.md#one-code-path.
/// </summary>
/// <param name="Services">The scope of this request or change: its <see cref="HomePortDb"/>, <c>SettingsStore</c>, <c>SecretStore</c>.</param>
/// <param name="Caller">
/// The person the change is made for. With a token it's the token's owner (always an Admin at that moment), with the
/// Admin group and marked <see cref="CurrentUser.IsScopedToken"/>. <see cref="CurrentUser.Meets"/> looks only at the
/// group, so it passes for a token: refuse <see cref="IsToken"/> explicitly for what only a person may do, and check
/// <see cref="Allows"/> for anything beyond what the endpoint's scope already covers.
/// </param>
/// <param name="Scopes">The token's scopes; null for a page, a session on the API, the command line or the setup call.</param>
internal sealed record AdminCall(IServiceProvider Services, CurrentUser Caller, AdminVia Via, IReadOnlySet<string>? Scopes = null)
{
    public HomePortDb Db => Services.GetRequiredService<HomePortDb>();

    public TimeProvider Time => Services.GetRequiredService<TimeProvider>();

    public DateTime Now => Time.GetUtcNow().UtcDateTime;

    /// <summary>True when the change comes from an API token (an agent or a script), not a person or the server.</summary>
    public bool IsToken => Via.TokenId is not null;

    /// <summary>
    /// Whether the call may do what <paramref name="scope"/> covers. A token needs the scope; everything else may do
    /// whatever its level allows (checked by the caller of the <c>*Admin</c> method, as today).
    /// </summary>
    public bool Allows(string scope) => Scopes is null || Scopes.Contains(scope);

    /// <summary>
    /// The only owner whose tabs and gated apps this call may change (a token's <see cref="ApiToken.OwnerScope"/>, such
    /// as Rigging's); null: no limit beyond scopes and level.
    /// </summary>
    public ItemOwner? OwnerScope { get; init; }

    /// <summary>
    /// The one check every <c>*Admin</c> method makes before changing, deleting or planning a change to an owned item
    /// (<see cref="Tab.Owner"/>, <see cref="GatedApp.Owner"/>): null when allowed, else the refusal. A call limited to
    /// one owner never touches anyone else's items, HomePort's own included.
    /// </summary>
    public AdminError? MayChange(ItemOwner owner) =>
        OwnerScope is { } only && owner != only
            ? new AdminError(StatusCodes.Status403Forbidden,
                $"This token only changes items owned by {ItemOwners.Name(only)}; this one belongs to {ItemOwners.Name(owner)}.", Code: "owner.not-yours")
            : null;

    /// <summary>The owner of an item this call creates: the token's owner scope, else HomePort.</summary>
    public ItemOwner OwnerForNew => OwnerScope ?? ItemOwner.HomePort;

    /// <summary>The longest <c>ownerRef</c>: the owner's own id for an item (a Rigging app id).</summary>
    public const int OwnerRefLimit = 100;

    /// <summary>
    /// The one check for an <c>ownerRef</c> a caller sends (<paramref name="value"/>; null or blank clears it): only a call
    /// limited to one owner sets one, on the items that owner has (<see cref="MayChange"/> sees to that), at most
    /// <see cref="OwnerRefLimit"/> printable characters once trimmed. Null when it may.
    /// </summary>
    public AdminError? MaySetOwnerRef(string? value)
    {
        if (OwnerScope is null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                "Only a token limited to one owner (a service such as Rigging) sets ownerRef, its own id for an item.", Code: "owner.ref-needs-owner");
        }

        var trimmed = value?.Trim() ?? string.Empty;
        return trimmed.Length > OwnerRefLimit || !IsPrintable(trimmed)
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"ownerRef is at most {OwnerRefLimit} printable characters.", Code: "validation")
            : null;
    }

    /// <summary>
    /// Whether <paramref name="text"/> is all visible characters and spaces: nothing invisible or that turns text around (a
    /// zero-width space, a right-to-left override), which could make an id look like another. Judged by whole characters,
    /// so one above U+FFFF (a tag character) counts as itself; a broken surrogate pair is refused.
    /// </summary>
    public static bool IsPrintable(string text) =>
        !text.EnumerateRunes().Any(r => r == System.Text.Rune.ReplacementChar || IsIgnorableMark(r.Value)
            || NotPrintable(System.Text.Rune.GetUnicodeCategory(r)));

    // The characters Unicode says to draw as nothing that aren't Format ones: the combining grapheme joiner, the Hangul
    // fillers, Khmer's inherent vowels, the Mongolian and other variation selectors. Ordinary combining accents still pass.
    private static bool IsIgnorableMark(int value) => value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5
        or (>= 0x180B and <= 0x180F) or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0100 and <= 0xE01EF);

    private static bool NotPrintable(System.Globalization.UnicodeCategory category) => category is System.Globalization.UnicodeCategory.Control
        or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
        or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.PrivateUse
        or System.Globalization.UnicodeCategory.OtherNotAssigned;

    /// <summary>An <c>ownerRef</c> as it's stored: trimmed, null when blank.</summary>
    public static string? OwnerRefValue(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// For a reorder by a call limited to one owner: null when <paramref name="ids"/> only moves that owner's items, so
    /// everyone else's keep their order among themselves (compared with <paramref name="current"/>); else the refusal.
    /// </summary>
    public AdminError? MayReorder(IReadOnlyList<int> ids, IReadOnlyList<int> current, IReadOnlyDictionary<int, ItemOwner> owners)
    {
        if (OwnerScope is not { } only)
        {
            return null;
        }

        var mismatch = ids.Where(id => owners[id] != only).Zip(current.Where(id => owners[id] != only)).FirstOrDefault(pair => pair.First != pair.Second);
        return mismatch == default ? null : MayChange(owners[mismatch.First]);
    }

    /// <summary>
    /// Set while a plan's steps run (<see cref="Plans.PlanRunner"/>): a High-risk part of a change is noted here instead
    /// of refused, so the plan says what needs an Admin's approval. Null for every other call.
    /// </summary>
    public List<string>? HighRiskNotes { get; init; }

    /// <summary>
    /// What the person gave to confirm it's them, for a change that asks (<see cref="ConfirmAsync"/>). Without it only
    /// something from the last minutes counts, so a caller that forgets it is refused.
    /// </summary>
    public Confirmation? Confirmation { get; init; }

    /// <summary>
    /// The one check for a change that a person confirms first (<see cref="Auth.Oidc.SignInProof"/>), run where it's made and
    /// inside its transaction: null when it may go on. Tokens have their own rules, and the server's command line and the
    /// first setup have no session to ask.
    /// </summary>
    public Task<AdminError?> ConfirmAsync(CancellationToken cancellationToken) =>
        IsToken || Via.Kind is AdminVia.Cli or AdminVia.Setup
            ? Task.FromResult<AdminError?>(null)
            : (Confirmation ?? new Confirmation(null)).RequireAsync(this, Auth.Oidc.SignInProof.SettingsPurpose, cancellationToken);

    /// <summary>As <see cref="ConfirmAsync(CancellationToken)"/>, for a page whose form asks for the code itself.</summary>
    public Task<AdminError?> ConfirmAsync(string? code, CancellationToken cancellationToken) =>
        (this with { Confirmation = Confirmation ?? new Confirmation(code) }).ConfirmAsync(cancellationToken);

    /// <summary>
    /// As <see cref="ConfirmAsync(string?, CancellationToken)"/>, where a password alone doesn't do while sensitive actions are
    /// confirmed: HomePort's address, its https and certificates. A code counts for the next saves too, as there.
    /// </summary>
    public async Task<AdminError?> ConfirmSecondStepAsync(string? code, CancellationToken cancellationToken)
    {
        if (IsToken || Via.Kind is AdminVia.Cli or AdminVia.Setup || !(await StepUp.SettingsAsync(Services, cancellationToken)).Required)
        {
            return await ConfirmAsync(code, cancellationToken);
        }

        if (Caller.Id is not { } id || await Db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } user)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "Your session has ended. Reload the page.", Code: "stepup.forbidden");
        }

        if (Via.Kind == AdminVia.Ui && Auth.Oidc.SignInProof.CodeCounts(Services, Caller, user.SecurityStamp))
        {
            return null;
        }

        var lastStep = user.TotpLastStep;
        var result = await FreshCode.CheckAsync(this, user, code, Auth.Oidc.SignInProof.SettingsPurpose, cancellationToken);
        // Only a code that was used: while single sign-on counts, nobody looks at what was typed.
        if (result == FreshCodeResult.Ok && user.TotpLastStep != lastStep)
        {
            Auth.Oidc.SignInProof.RememberCode(this, user.SecurityStamp);
        }

        return FreshCode.Refusal(result);
    }

    /// <summary>
    /// The one check for a High-risk part of a change (<paramref name="what"/>): noted while planning
    /// (<see cref="HighRiskNotes"/>); else refused for a token without <c>admin:high</c> (<paramref name="refusal"/>);
    /// people decide by their level, as on the admin pages.
    /// </summary>
    public AdminError? HighRisk(string what, string refusal)
    {
        if (HighRiskNotes is { } notes)
        {
            notes.Add(what);
            return null;
        }

        return IsToken && !Allows(AdminApi.AgentScopes.AdminHigh)
            ? new AdminError(StatusCodes.Status403Forbidden, refusal, Code: "auth.high-risk")
            : null;
    }

    /// <summary>
    /// Set when a trusted token calls a route that changes its own items (<see cref="ApiTokens.ApiTokenTrust"/>).
    /// </summary>
    public ApiTokens.TrustedUse? Trust { get; init; }

    /// <summary>The call applies only because it's trusted: its token has no <c>config:apply</c>.</summary>
    public bool OnlyTrusted => Trust is not null && !Allows(AdminApi.AgentScopes.ConfigApply);

    /// <summary>
    /// <see cref="HighRisk"/> for a change to one of the call's own items (<see cref="MayChange"/> already checked),
    /// which a trusted token may make without approval.
    /// </summary>
    public AdminError? HighRiskOnOwnItem(string what, string refusal) =>
        HighRiskNotes is null && Trust is not null ? null : HighRisk(what, refusal);

    /// <summary>
    /// A token that may plan but not apply (no <c>config:apply</c>): every plan it makes needs a person's approval before
    /// it applies, even when all its steps are Normal risk (<see cref="AdminApi.PlanRules"/>).
    /// </summary>
    public bool IsPlanOnly => IsToken && !Allows(AdminApi.AgentScopes.ConfigApply);

    /// <summary>
    /// Whether this call may approve a plan: an Admin on an admin page, or the <c>admin</c> command on the server. Never a
    /// token whatever its scopes (<c>admin:high</c> included), the setup call, or a session through the API.
    /// </summary>
    public bool MayApprove =>
        !IsToken && !Caller.IsScopedToken && Caller.GroupId == GroupLevels.Admin && Via.Kind is AdminVia.Ui or AdminVia.Cli;

    /// <summary>An admin page's change, by the caller the page re-read (<c>AdminPage.RunAsCallerAsync</c>).</summary>
    public static AdminCall ForPage(IServiceProvider scope, CurrentUser caller) => new(scope, caller, AdminVia.Page);

    /// <summary>An <c>admin</c> command's change, by the "command line" Admin.</summary>
    public static AdminCall ForCommandLine(IServiceProvider scope) => new(scope, AdminCommands.Caller, AdminVia.CommandLine);

    /// <summary>
    /// For minimal API handlers under <c>/api/admin/v1</c>: <c>async (AdminCall call, ...) =&gt;</c>. The endpoint's
    /// authorization (<c>RequireAdminApi</c>) has already decided who the caller is.
    /// </summary>
    public static ValueTask<AdminCall?> BindAsync(HttpContext http) =>
        ValueTask.FromResult(AdminApi.AgentAuth.CallFor(http));
}
