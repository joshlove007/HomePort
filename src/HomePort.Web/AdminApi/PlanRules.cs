using HomePort.Data;
using HomePort.Web.Admin;

namespace HomePort.Web.AdminApi;

/// <summary>
/// When a config plan (<see cref="AgentPlan"/>) needs a person's approval before it applies, decided once when it's
/// made: whenever its creator was a plan-only token (<see cref="AdminCall.IsPlanOnly"/>: <c>config:plan</c> without
/// <c>config:apply</c>, a Rigging token for example), whatever the steps' risk; and whenever any step is High risk,
/// whoever made it. Approving is for people only (<see cref="AdminCall.MayApprove"/>). The plan engine builds on this.
/// </summary>
internal static class PlanRules
{
    public static bool NeedsApproval(bool planOnly, AdminRisk riskiest) => planOnly || riskiest == AdminRisk.High;

    /// <summary>A new plan's row as <paramref name="call"/> makes it: who, through what, and the approval it will need.</summary>
    public static AgentPlan New(AdminCall call, string id, string hash, AdminRisk riskiest, TimeSpan lifetime)
    {
        var now = call.Now;
        return new AgentPlan
        {
            Id = id,
            Status = "pending",
            Hash = hash,
            Risk = riskiest.ToString(),
            PlanOnly = call.IsPlanOnly,
            NeedsApproval = NeedsApproval(call.IsPlanOnly, riskiest),
            CreatedByUserId = call.Caller.Id,
            CreatedByTokenId = call.Via.TokenId,
            CreatedVia = call.Via.Stamp,
            Created = now,
            Expires = now + lifetime,
        };
    }
}
