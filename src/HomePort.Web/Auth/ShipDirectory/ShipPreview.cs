using HomePort.Data;

namespace HomePort.Web.Auth.ShipDirectory;

/// <param name="Quiet">Nobody's account changes: shown last, and folded.</param>
internal sealed record ShipPreviewSection(string Title, IReadOnlyList<ShipPlanRow> Rows, bool Quiet);

/// <summary>One thing that happens when it's turned on, and to whom.</summary>
internal sealed record ShipPreviewChange(string One, string Many, IReadOnlyList<ShipPlanRow> Rows);

/// <summary>The plan as the page shows it: what an Admin has to look at first, every row in exactly one section.</summary>
internal static class ShipPreview
{
    private const string NoAccount = "Not in a linked group, so no account";
    private const string StaysDisabled = "Stays disabled";

    private static readonly (string Title, Func<ShipPlanRow, bool> Has)[] Order =
    [
        ("Old accounts with the same user name", r => r.IsOldAccount),
        ("Blocked now, and SHIP gives them access", r => r.IsBlockedNow),
        ("Would lose access", r => r.Outcome == ShipOutcome.LosesAccess),
        ("Would lose access: not in a linked group", r => r is { Outcome: ShipOutcome.NotInLinkedGroup, AccountId: not null }),
        ("Would get a lower level", r => r.Outcome == ShipOutcome.LevelChange && r.After > r.Before),
        ("New Admins and Co-Admins", r => r.Outcome is ShipOutcome.LevelChange or ShipOutcome.NewAccount or ShipOutcome.GetsAccessBack && r.After <= GroupLevels.CoAdmin),
        ("Admins and Co-Admins matched by user name", r => r.NeedsTick && r.Outcome != ShipOutcome.CantTell),
        ("Needs sorting out first", r => r.Outcome == ShipOutcome.Conflict),
        ("Can't tell yet", r => r.Outcome == ShipOutcome.CantTell),
        ("Would get a higher level", r => r.Outcome == ShipOutcome.LevelChange),
        ("Would get access back", r => r.Outcome == ShipOutcome.GetsAccessBack),
        ("Would get an account", r => r.Outcome == ShipOutcome.NewAccount),
        (NoAccount, r => r.Outcome == ShipOutcome.NotInLinkedGroup),
        (StaysDisabled, r => r.Outcome == ShipOutcome.StaysDisabled),
        ("Keeps the same level", _ => true),
    ];

    /// <summary>The sections that have rows.</summary>
    public static List<ShipPreviewSection> Sections(ShipPlan plan) =>
        [
            .. plan.Rows
                .GroupBy(row => Array.FindIndex(Order, section => section.Has(row)))
                .OrderBy(section => IsQuiet(section.Key))
                .ThenBy(section => section.Key)
                .Select(section => new ShipPreviewSection(Order[section.Key].Title,
                [
                    // The marked ones first, then the most powerful, by what they have or would get.
                    .. section.OrderByDescending(r => r.NeedsTick || r.NeedsSorting)
                        .ThenByDescending(r => r.MaybeNotAPerson)
                        .ThenBy(r => Math.Min(r.Before ?? int.MaxValue, r.After ?? int.MaxValue))
                        .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
                ], IsQuiet(section.Key))),
        ];

    private static bool IsQuiet(int section) => Order[section].Title is NoAccount or StaysDisabled;

    /// <summary>What turning it on does with these <paramref name="ticks"/>, the worst first. Only what happens to somebody.</summary>
    public static List<ShipPreviewChange> Changes(ShipPlan plan, IReadOnlySet<int> ticks)
    {
        ShipPreviewChange Of(string one, string many, Func<ShipPlanRow, bool> which) =>
            new(one, many, [.. plan.Rows.Where(which).OrderBy(r => r.Before ?? r.After ?? int.MaxValue).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)]);
        bool Ticked(ShipPlanRow row) => row.AccountId is { } id && ticks.Contains(id);

        return
        [
            .. new[]
            {
                Of("account loses access", "accounts lose access", r => r is { IsLoss: true, After: null } || r is { IsOldAccount: true, Before: not null } && !Ticked(r)),
                Of("account gets a lower level", "accounts get a lower level", r => r is { IsLoss: true, After: not null }),
                Of("account gets a higher level", "accounts get a higher level", r => r is { Outcome: ShipOutcome.LevelChange, IsLoss: false }),
                Of("account gets access back", "accounts get access back", r => r.Outcome == ShipOutcome.GetsAccessBack && (!r.NeedsTick || Ticked(r))),
                Of("new account is made", "new accounts are made", r => r.Outcome == ShipOutcome.NewAccount),
            }.Where(c => c.Rows.Count > 0),
        ];
    }

    public static IReadOnlyList<ShipPlanRow> Search(IReadOnlyList<ShipPlanRow> rows, string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? rows
            : [.. rows.Where(r => r.Name.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) || r.DisplayName?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true ||
                r.ShipName?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true)];
}
