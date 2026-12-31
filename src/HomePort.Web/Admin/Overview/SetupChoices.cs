using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;

namespace HomePort.Web.Admin.Overview;

/// <summary>
/// The setup steps an Admin said aren't for this install, stored as the <c>overview</c> settings section. Hiding the
/// homepage's step means the homepage isn't used at all (<see cref="HomepageTab.Off"/>). Steps that protect the install
/// (two-factor sign-in, security alerts, a backup) can't be hidden.
/// </summary>
internal sealed class SetupChoices
{
    public const string Section = "overview";

    public const string Homepage = "homepage";
    public const string Import = "import";
    public const string Gate = "gate";

    /// <summary>The steps hidden by "Not for me"; the homepage has its own page to turn it on again.</summary>
    private static readonly string[] Optional = [Import, Gate];

    public List<string>? Hidden { get; set; }

    public bool Hides(string step) => Hidden?.Contains(step, StringComparer.Ordinal) == true;

    /// <summary>How many hidden steps the Overview offers to show again.</summary>
    public int HiddenOptional => Optional.Count(Hides);

    public static Task<SetupChoices> LoadAsync(SettingsStore settings, CancellationToken cancellationToken) =>
        settings.GetAsync<SetupChoices>(Section, cancellationToken);

    /// <summary>Hides an optional step, or shows it again. For the homepage, see <see cref="HomepageTab"/>.</summary>
    public static async Task<AdminError?> SetAsync(HomePortDb db, CurrentUser caller, TimeProvider time, string step, bool hidden, CancellationToken cancellationToken)
    {
        if (!caller.Meets(GroupLevels.Admin))
        {
            return AdminError.NotAuthorized;
        }

        return Optional.Contains(step, StringComparer.Ordinal)
            ? await SaveAsync(db, caller, time, step, hidden, cancellationToken)
            : AdminError.Invalid(nameof(step));
    }

    public static async Task<AdminError?> ShowAllAsync(HomePortDb db, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken)
    {
        foreach (var step in Optional)
        {
            if (await SetAsync(db, caller, time, step, hidden: false, cancellationToken) is { } error)
            {
                return error;
            }
        }

        return null;
    }

    /// <summary>Saves the choice with its audit entry; nothing when it's already so. The caller has been checked.</summary>
    internal static async Task<AdminError?> SaveAsync(HomePortDb db, CurrentUser caller, TimeProvider time, string step, bool hidden, CancellationToken cancellationToken)
    {
        var settings = new SettingsStore(db, time);
        var choices = await LoadAsync(settings, cancellationToken);
        if (choices.Hides(step) == hidden)
        {
            return null;
        }

        choices.Hidden = [.. (choices.Hidden ?? []).Where(name => name != step), .. hidden ? [step] : Array.Empty<string>()];
        AdminAudit.Add(db, caller, time, "config.update", step == Homepage
            ? hidden ? "Homepage: turned off" : "Homepage: in use again"
            : $"Overview: setup step '{step}' {(hidden ? "hidden" : "shown again")}");
        await settings.SaveAsync(Section, choices, cancellationToken);
        return null;
    }
}
