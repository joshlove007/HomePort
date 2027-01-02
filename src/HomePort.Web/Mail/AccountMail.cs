namespace HomePort.Web.Mail;

/// <summary>How many of the separate messages to a person went out, and why the last one that didn't, didn't.</summary>
internal sealed record MailDelivery(int Sent, int Failed, string? Error)
{
    /// <summary>The server gave no answer in time, so the next message would wait as long.</summary>
    public bool NoAnswer { get; init; }

    /// <summary>For the audit log, or null when everything went out.</summary>
    public string? Problem => Failed == 0 ? null
        : Sent + Failed == 1 ? Error
        : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Failed} of {Sent + Failed} emails couldn't be sent: {Error}");
}

/// <summary>
/// Email to a person at all their addresses (<see cref="MailAddresses.Of"/>): a separate message to each, so no address
/// is shown to another, and one that fails doesn't stop the rest. Called from background work.
/// </summary>
internal static class AccountMail
{
    /// <summary>
    /// Sends to the first address now and to the others through the outbox's queue for copies.
    /// <paramref name="done"/> runs once all were tried, in the scope that tried the last one.
    /// </summary>
    public static async Task SendAsync(
        IServiceProvider services, IReadOnlyList<string> addresses, Func<string, OutgoingMail> compose,
        Func<IServiceProvider, MailDelivery, CancellationToken, Task> done, CancellationToken cancellationToken)
    {
        var first = await SendEachAsync(services, addresses.Take(1), compose, cancellationToken);
        var rest = addresses.Skip(1).ToList();
        if (rest.Count == 0)
        {
            await done(services, first, cancellationToken);
            return;
        }

        var queued = services.GetRequiredService<MailOutbox>().TryQueueCopies(async (provider, token) =>
        {
            var others = await SendEachAsync(provider, rest, compose, token);
            await done(provider, new(first.Sent + others.Sent, first.Failed + others.Failed, others.Error ?? first.Error), token);
        });
        if (!queued)
        {
            await done(services, new(first.Sent, first.Failed + rest.Count, "The email queue is full."), cancellationToken);
        }
    }

    private static async Task<MailDelivery> SendEachAsync(
        IServiceProvider services, IEnumerable<string> addresses, Func<string, OutgoingMail> compose, CancellationToken cancellationToken)
    {
        var mailer = services.GetRequiredService<Mailer>();
        var server = await mailer.ReadServerAsync(cancellationToken);
        var (sent, failed) = (0, 0);
        string? error = null;
        var noAnswer = false;
        foreach (var address in addresses)
        {
            try
            {
                await mailer.SendAsync(server, compose(address), cancellationToken);
                sent++;
            }
            catch (MailException exception)
            {
                failed++;
                error = exception.Message;
                noAnswer |= exception.Failure == MailFailure.Timeout;
            }
        }

        return new(sent, failed, error) { NoAnswer = noAnswer };
    }
}
