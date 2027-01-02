namespace HomePort.Web.Mail;

/// <summary>
/// Sending email through the SMTP server set on <c>/admin/email</c> (<see cref="Mailer"/>), and the background queue
/// for work that sends it (<see cref="MailOutbox"/>).
/// </summary>
internal static class MailSetup
{
    public static void AddHomePortMail(this WebApplicationBuilder builder)
    {
        builder.Services.AddScoped<Mailer>();
        builder.Services.AddSingleton<MailOutbox>();
        builder.Services.AddSingleton<HomePort.Data.IAdminEmailNotice, AdminEmailNotice>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<MailOutbox>());
    }
}
