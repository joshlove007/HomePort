using HomePort.Data;

namespace HomePort.Web.Auth.ShipDirectory;

internal sealed record ShipPreviewSection(string Title, IReadOnlyList<ShipPlanRow> Rows);

/// <summary>The plan as the page shows it: what an Admin has to look at first, every row in exactly one section.</summary>
internal static class ShipPreview
{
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
        ("Not in a linked group, so no account", r => r.Outcome == ShipOutcome.NotInLinkedGroup),
        ("Stays disabled", r => r.Outcome == ShipOutcome.StaysDisabled),
        ("Keeps the same level", _ => true),
    ];

    /// <summary>The sections that have rows.</summary>
    public static List<ShipPreviewSection> Sections(ShipPlan plan) =>
        [
            .. plan.Rows
                .GroupBy(row => Array.FindIndex(Order, section => section.Has(row)))
                .OrderBy(section => section.Key)
                .Select(section => new ShipPreviewSection(Order[section.Key].Title,
                [
                    // The marked ones first, then the most powerful, by what they have or would get.
                    .. section.OrderByDescending(r => r.NeedsTick || r.NeedsSorting)
                        .ThenByDescending(r => r.MaybeNotAPerson)
                        .ThenBy(r => Math.Min(r.Before ?? int.MaxValue, r.After ?? int.MaxValue))
                        .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
                ])),
        ];

    public static IReadOnlyList<ShipPlanRow> Search(IReadOnlyList<ShipPlanRow> rows, string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? rows
            : [.. rows.Where(r => r.Name.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) || r.DisplayName?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true ||
                r.ShipName?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true)];
}
