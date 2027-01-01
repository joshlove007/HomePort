using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary><see cref="SecondStepRules.Table"/>, every combination of it, by itself and through HomePort.</summary>
public sealed class SecondStepRulesTests : IDisposable
{
    private const string Issuer = "https://login.microsoftonline.com/0a1b2c3d-0000-4000-8000-00000000abcd/v2.0";

    private const string OtherIssuer = "https://login.microsoftonline.com/0a1b2c3d-0000-4000-8000-00000000ffff/v2.0";

    private static readonly bool[] YesNo = [true, false];

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    /// <summary>When the password alone is enough, written out apart from the table: all of it has to be known for certain.</summary>
    private static bool HasNone(SecondStepFacts f) =>
        !f.LinkedBefore
        || f.Sso == SsoCounts.NotAllAlong
        || (f.Readable && !f.Saved && (!f.Trusted || !f.On))
        || (f.Readable && !f.Saved && f.Sso == SsoCounts.Yes && f.Document == SaysWho.Another)
        || (f.Readable && !f.Saved && f.Sso == SsoCounts.Yes && f.Document == SaysWho.Nothing && f.Remembered == SaysWho.Another);

    private static bool Counts(SecondStepFacts f) =>
        f is { LinkedBefore: true, Sso: SsoCounts.Yes, Saved: false, Trusted: true, On: true, Readable: true } &&
        (f.Document == SaysWho.Theirs || (f.Document == SaysWho.Nothing && (f.Remembered == SaysWho.Theirs || (f.Remembered == SaysWho.Nothing && f.Fits))));

    private static IEnumerable<SecondStepFacts> All() =>
        from before in YesNo
        from sso in Enum.GetValues<SsoCounts>()
        from saved in YesNo
        from trusted in YesNo
        from enabled in YesNo
        from document in Enum.GetValues<SaysWho>()
        from remembered in Enum.GetValues<SaysWho>()
        from fits in YesNo
        from readable in YesNo
        select new SecondStepFacts(before, sso, saved, trusted, enabled, document, remembered, fits, readable);

    [Fact]
    public void Every_combination_has_the_answer_written_out_here_and_every_row_is_used()
    {
        Assert.All(All(), facts => Assert.Equal(HasNone(facts) ? SecondStep.None : Counts(facts) ? SecondStep.Has : SecondStep.NotNow, SecondStepRules.Answer(facts)));
        Assert.Equal(SecondStepRules.Table, SecondStepRules.Table.Where(rule => All().Any(facts => SecondStepRules.Table.First(r => r.Matches(facts)) == rule)));
    }

    [Fact]
    public void A_password_does_only_without_a_second_step_or_when_the_only_one_is_unclear()
    {
        var all = (from code in YesNo from asked in YesNo from counting in Enumerable.Range(0, 4) from unclear in YesNo from notNow in YesNo
                   where counting > 0 || !unclear select new ConfirmFacts(code, asked, counting, unclear, notNow)).ToList();
        Assert.All(all, f => Assert.Equal(
            f.Code ? ConfirmsWith.Code
            : !f.Asked ? ConfirmsWith.Password
            : f is { Counting: 1, Unclear: true, NotNow: false } ? ConfirmsWith.ProviderOrPassword
            : f.Counting > 0 ? ConfirmsWith.Provider
            : f.NotNow ? ConfirmsWith.NotNow
            : ConfirmsWith.Password, ConfirmRules.Answer(f)));
        Assert.Equal(ConfirmRules.Table, ConfirmRules.Table.Where(rule => all.Any(f => ConfirmRules.Table.First(r => r.Matches(f)) == rule)));
    }

    [Fact]
    public async Task HomePort_answers_every_combination_by_the_table()
    {
        var user = await _test.AddUserAsync("alice", GroupLevels.Admin, change: u => u.PasswordHash = "made-up");
        await _test.ConfigureAsync("entra", provider: p => (p.DiscoveryUrl, p.TenantId) = (string.Empty, "contoso.example"));
        var caller = new CurrentUser(user.Id, user.Username, user.GroupId, "session");
        var (now, seen) = (DateTime.UtcNow, 0);
        await _test.WithDbAsync(db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "entra", Issuer = Issuer, Subject = "sub-alice", UserId = user.Id, Linked = now });
            db.Sessions.Add(new Session { Id = "session", UserId = user.Id, Created = now.AddHours(-1), LastSeen = now, Expires = now.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });

        // What can't be read has its own test (Settings_that_cant_be_read_take_nobodys_second_step).
        foreach (var facts in All().Where(facts => facts.Readable))
        {
            // A link made with the settings as they are is from after the last save, so that can't be since the session began. And
            // one from since the session began is from after any save before it.
            if (facts.LinkedBefore ? facts is { Fits: true, Saved: true } : facts is { Fits: false, Saved: false })
            {
                continue;
            }

            await ArrangeAsync(facts, now);
            await using var scope = _test.App.Services.CreateAsyncScope();
            var links = await StepUp.SecondStepLinksAsync(scope.ServiceProvider, user.Id, "session", Ct);
            var answer = links.Counting.Count > 0 ? SecondStep.Has : links.NotNow.Count > 0 ? SecondStep.NotNow : SecondStep.None;
            Assert.True(SecondStepRules.Answer(facts) == answer, $"{facts}: {answer}");
            var offer = (await SignInProof.OfferForPageAsync(scope.ServiceProvider, caller, ConfirmNeed.Any, Ct))!;
            Assert.True(offer.Password == HasNone(facts), $"{facts}: {offer}");
            seen++;
        }

        Assert.True(seen > 600, $"{seen}");
    }

    private async Task ArrangeAsync(SecondStepFacts facts, DateTime now)
    {
        ((MemoryCache)_test.App.Services.GetRequiredService<IMemoryCache>()).Clear();
        (_test.Idp.DiscoveryDown, _test.Idp.TokenIssuer) = (facts.Document == SaysWho.Nothing, facts.Document == SaysWho.Another ? OtherIssuer : Issuer);
        await using var scope = _test.App.Services.CreateAsyncScope();
        var (db, store) = (scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider.GetRequiredService<SettingsStore>());
        var (section, before, since) = (OidcProviderSettings.SectionFor("entra"), now.AddHours(-3), now.AddMinutes(-30));
        var provider = await store.GetAsync<OidcProviderSettings>(section, Ct);
        (provider.Enabled, provider.TrustProviderTwoFactor) = (facts.On, facts.Trusted);
        await store.SaveAsync(section, provider, Ct);
        await store.SaveAsync(StepUpSettings.Section, new StepUpSettings { AcceptSso = facts.Sso == SsoCounts.Yes }, Ct);
        await store.SaveAsync("known-issuer.entra", facts.Remembered == SaysWho.Nothing ? new KnownIssuers.Known() : new KnownIssuers.Known
        {
            Address = OidcPresets.Find("entra")!.DiscoveryUrlFor(provider),
            ClientId = provider.ClientId,
            Issuer = facts.Remembered == SaysWho.Theirs ? Issuer : OtherIssuer,
        }, Ct);
        var saved = facts.Saved ? since : before;
        await db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, saved), Ct);
        await db.Settings.Where(s => s.Name == StepUpSettings.Section).ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, facts.Sso == SsoCounts.SwitchedOffSince ? since : before), Ct);
        // Made before the session or after it, and before the last save or after it.
        var linked = !facts.LinkedBefore ? now.AddMinutes(facts.Fits ? -10 : -40) : facts.Fits ? now.AddHours(-2) : now.AddDays(-2);
        await db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, linked), Ct);
    }
}
