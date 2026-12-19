using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Mail;

namespace HomePort.Web.Plugins.ShuckStop;

/// <summary>
/// What the ShuckStop settings page saves. Where the deal list comes from and who gets the emails are an admin's (as
/// in the config API): a co-admin's save keeps the stored feed and addresses, so nobody else can make HomePort fetch
/// an address of their choosing or send mail to one.
/// </summary>
internal static class ShuckStopAdmin
{
    public const string AdminOnly = "Only admins can change the deal list address and who gets the emails.";

    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, ShuckStopSettings submitted, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var admin = caller.GroupId == GroupLevels.Admin;
        var next = Effective(submitted, await ShuckStopSettings.ReadAsync(store, cancellationToken), caller);
        if (admin && next.FeedUrl.Length > 0 && !PluginNetwork.IsUsableUrl(next.FeedUrl, out _))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The deal list address must be http:// or https:// without a user name or password");
        }

        if (admin && next.EmailList().Where(address => !MailAddresses.IsUsable(address)).ToList() is { Count: > 0 } bad)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Not an email address: {string.Join(", ", bad)}");
        }

        if (next.CronEnabled && !CronPlan.IsValid(next.CronSchedule))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The schedule isn't a cron expression HomePort understands");
        }

        AdminAudit.Add(services.GetRequiredService<HomePortDb>(), caller, services.GetRequiredService<TimeProvider>(), "shuckstop.settings", admin
            ? string.Create(CultureInfo.InvariantCulture, $"ShuckStop: enabled, feedUrl, models, sizes, cron; {next.EmailList().Count} address(es)")
            : "ShuckStop: enabled, models, sizes, cron");
        await store.SaveAsync(ShuckStopSettings.Section, next, cancellationToken);
        return null;
    }

    /// <summary><paramref name="submitted"/>, with the stored feed and addresses unless the caller is an admin.</summary>
    internal static ShuckStopSettings Effective(ShuckStopSettings submitted, ShuckStopSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        var next = FormSnapshot.Copy(submitted);
        next.CronSchedule = submitted.CronSchedule.Trim();
        next.FeedUrl = admin ? submitted.FeedUrl.Trim() : stored.FeedUrl;
        next.Emails = admin ? string.Join(", ", submitted.EmailList()) : stored.Emails;
        return next;
    }
}
