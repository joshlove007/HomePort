using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>
/// A config plan: a proposed set of admin changes, made by a person or a token, that applies only as a whole and, when
/// it needs approval, only after an Admin approved it in HomePort. The plan engine (plan, approve, apply) fills it;
/// this row is what it keeps. Two rules are decided when the plan is made and never change afterwards:
/// <list type="bullet">
/// <item><see cref="PlanOnly"/>: made by a token without <c>config:apply</c>. Such a plan always needs a person's
/// approval, even when every step is Normal risk (tabs, say).</item>
/// <item><see cref="NeedsApproval"/>: <see cref="PlanOnly"/>, or any step is High risk.</item>
/// </list>
/// No token can approve a plan, whatever its scopes.
/// </summary>
public sealed class AgentPlan
{
    /// <summary><c>pl_</c> and random characters; also in the approval link <c>/admin/plans/{id}</c>.</summary>
    [MaxLength(40)]
    public required string Id { get; set; }

    /// <summary>
    /// <c>pending</c>, <c>applied</c>, <c>stale</c> (something it touches changed, or a step was refused, when an Admin
    /// tried to apply it), <c>rejected</c> (by an Admin), <c>cancelled</c> (by its maker) or <c>expired</c>.
    /// </summary>
    [MaxLength(12)]
    public required string Status { get; set; }

    /// <summary>Why it was rejected, cancelled or went stale, in HomePort's words or the rejecting Admin's; for the agent.</summary>
    [MaxLength(500)]
    public string? Reason { get; set; }

    /// <summary>SHA-256 of <see cref="Operations"/> as stored (lower-case hex), worked out by HomePort: an approval is for exactly these.</summary>
    [MaxLength(64)]
    public required string Hash { get; set; }

    /// <summary>The plan in words, as people read it before approving. Never a secret's value.</summary>
    public string? Text { get; set; }

    /// <summary>The operations to apply (JSON), with the ETags they were planned against.</summary>
    public string? Operations { get; set; }

    /// <summary><c>Normal</c> or <c>High</c>: the riskiest step.</summary>
    [MaxLength(10)]
    public required string Risk { get; set; }

    /// <summary>Made by a token that may plan but not apply (no <c>config:apply</c>).</summary>
    public bool PlanOnly { get; set; }

    /// <summary>Applies only after a person approved it: <see cref="PlanOnly"/>, or a High-risk step.</summary>
    public bool NeedsApproval { get; set; }

    /// <summary>The person it was made for (a token's Admin). Not a foreign key, so history survives deleting the user.</summary>
    public int? CreatedByUserId { get; set; }

    /// <summary>The API token that made it; null when a person did.</summary>
    public int? CreatedByTokenId { get; set; }

    /// <summary>
    /// The maker's own id for the plan (Rigging's correlation id), so it finds the plan again; unique per token. Plans
    /// aren't pruned, so it stays findable with the plan's final status.
    /// </summary>
    [MaxLength(100)]
    public string? ClientRef { get; set; }

    /// <summary>
    /// The owner whose tokens all share this plan (<c>rigging</c>: any of Rigging's tokens finds it, a replacement too);
    /// null when only its maker does. Kept on the plan, so clearing the old token changes nothing.
    /// </summary>
    [MaxLength(20)]
    public string? SharedOwner { get; set; }

    /// <summary>Through what it was made, as <see cref="AuditEntry.Via"/> records it (<c>api:12</c>, <c>ui</c>, <c>cli</c>).</summary>
    [MaxLength(100)]
    public string? CreatedVia { get; set; }

    public DateTime Created { get; set; }

    /// <summary>Past this it can't be approved or applied; it has to be planned again.</summary>
    public DateTime Expires { get; set; }

    /// <summary>The Admin who approved it (always a person, never a token).</summary>
    public int? ApprovedByUserId { get; set; }

    public DateTime? Approved { get; set; }

    public DateTime? Applied { get; set; }
}
