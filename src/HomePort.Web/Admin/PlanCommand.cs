using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using HomePort.Web.Plans;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin;

/// <summary>Interactive approval of a plan, with the same hash and High-risk checks as the approval page.</summary>
internal static class PlanCommand
{
    public static async Task<int> RunAsync(IServiceProvider services, AdminCommands.Command command, TextReader input, TextWriter output, bool interactive)
    {
        if (!interactive)
        {
            return await AdminCommands.RefuseAsync(services, command, output, "Plan approval needs an interactive terminal (docker exec -it); redirected input is refused.");
        }

        var plan = await AdminCommands.InScopeAsync(services, (_, db) => db.AgentPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == command.Plan));
        if (plan is null)
        {
            return await AdminCommands.RefuseAsync(services, command, output, "There's no such plan.");
        }

        if (PlansAdmin.IsAddressChange(PlanDocument.Parse(plan.Operations)))
        {
            return await AdminCommands.RefuseAsync(services, command, output, PlansAdmin.AddressOnPage.Message);
        }

        foreach (var line in (plan.Text ?? "This plan has no description.").Split('\n'))
        {
            await output.WriteLineAsync(Safe(line));
        }
        var preview = await AdminCommands.InScopeAsync(services, async (scope, _) =>
            await PlansAdmin.PreviewAsync(AdminCall.ForCommandLine(scope), plan, CancellationToken.None));
        if (preview.Count == 0 || preview.Any(step => step.Error is not null || step.Changed))
        {
            return await AdminCommands.RefuseAsync(services, command, output, "The plan can't be previewed as made; ask the agent to make it again.");
        }

        foreach (var step in preview)
        {
            foreach (var change in step.Changes)
            {
                await output.WriteLineAsync($"{Safe(change.Kind)} {Safe(AuditRedaction.Redact(change.Name))}: {Safe(change.Action)}");
                foreach (var field in change.Fields)
                {
                    await output.WriteLineAsync($"  {Safe(field.Label)}: {Safe(AuditRedaction.Redact(field.Before)) ?? "(none)"} -> {Safe(AuditRedaction.Redact(field.After)) ?? "(none)"}");
                }
            }
        }

        await output.WriteLineAsync($"Plan {plan.Id}, {plan.Risk} risk. Approve? [y/N]");
        if (!string.Equals((await input.ReadLineAsync())?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
        {
            return await AdminCommands.RefuseAsync(services, command, output, "Plan not approved.");
        }

        var needsCode = plan.Risk == nameof(AdminRisk.High) &&
                        (await AdminCommands.InScopeAsync(services, (scope, _) => StepUp.SettingsAsync(scope, CancellationToken.None))).Required;
        var code = command.Code;
        if (needsCode && string.IsNullOrWhiteSpace(code))
        {
            await output.WriteLineAsync("Current two-factor code: ");
            code = await input.ReadLineAsync();
        }

        var outcome = await AdminCommands.InScopeAsync(services, async (scope, db) =>
        {
            var call = AdminCall.ForCommandLine(scope);
            if (needsCode)
            {
                var user = await ApproverAsync(db, plan, command.User);
                if (user is null)
                {
                    var message = "Choose an Admin with two-factor sign-in using --for <user>, or approve it on its page.";
                    return new PlansAdmin.Outcome(false, message, new AdminError(StatusCodes.Status403Forbidden, message, Code: "plan.needs-2fa"));
                }

                call = call with { Caller = call.Caller with { Id = user.Id } };
            }

            return await PlansAdmin.ApproveAsync(call, plan.Id, plan.Hash, code, CancellationToken.None);
        });
        if (outcome.Error is not null)
        {
            return await AdminCommands.RefuseAsync(services, command, output, outcome.Message);
        }

        await output.WriteLineAsync(outcome.Message);
        return 0;
    }

    private static string? Safe(string? text) => text is null ? null : new string([.. text.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator ? '?' : c)]);

    private static async Task<User?> ApproverAsync(HomePortDb db, AgentPlan plan, string? name)
    {
        if (name is not null)
        {
            return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username == name && u.GroupId == GroupLevels.Admin && !u.Locked && !u.Disabled);
        }

        var admins = await db.Users.AsNoTracking().Where(u => u.GroupId == GroupLevels.Admin && !u.Locked && !u.Disabled).ToListAsync();
        var withTwoFactor = await UserSignIns.WithTwoFactorAsync(db, CancellationToken.None);
        return admins.FirstOrDefault(u => u.Id == plan.CreatedByUserId && withTwoFactor.Contains(u.Id))
            ?? (admins.Where(u => withTwoFactor.Contains(u.Id)).ToList() is { Count: 1 } only ? only[0] : null);
    }
}
