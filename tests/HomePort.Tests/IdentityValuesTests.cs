using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Identity;

namespace HomePort.Tests;

public sealed class IdentityValuesTests
{
    private static readonly IdentityDefaults Directory = IdentityDefaults.ForDirectory("activeDirectory");
    private static readonly IdentityDefaults Entra = IdentityDefaults.ForProvider("preferred_username", entra: true);
    private static readonly IdentityDefaults Generic = IdentityDefaults.ForProvider(null, entra: false);
    private static readonly string[] AltMails = ["ann.alt@corp.example"];

    [Fact]
    public void Preview_claims_older_than_a_day_are_dropped_by_the_timer_even_if_nobody_opens_the_preview()
    {
        var clock = new ManualTimers { StoppedAt = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero) };
        using var previews = new IdentityPreviews(clock);
        using var claims = JsonDocument.Parse("""{"name":"Ada Admin"}""");
        previews.RememberClaims(1, "entra", claims.RootElement);
        clock.Advance(TimeSpan.FromHours(12));
        previews.RememberClaims(2, "entra", claims.RootElement);

        clock.Advance(TimeSpan.FromHours(13));
        clock.FireAll();

        Assert.Equal(1, previews.KeptClaims);
        Assert.Null(previews.LastClaims(1, "entra"));
        Assert.NotNull(previews.LastClaims(2, "entra"));
    }

    [Fact]
    public void Proxy_addresses_give_only_their_smtp_entries_lower_case_and_once()
    {
        var mapping = new IdentityMapping { OtherEmails = ["proxyAddresses", "otherMailbox"] };
        var person = Person(new()
        {
            ["proxyAddresses"] = ["SMTP:Primary@Corp.Example", "smtp:alias@corp.example", "X500:/o=corp/cn=alias", "sip:alias@corp.example", "not an address"],
            ["otherMailbox"] = ["ALIAS@corp.example", "home@example.test", "guest@guest.com"],
        });

        var values = IdentityValues.FromDirectory(person, mapping, Directory)!;

        Assert.Equal(["primary@corp.example", "alias@corp.example", "home@example.test"], values.OtherEmails);
    }

    [Fact]
    public void An_entry_that_wasnt_read_changes_nothing_but_an_empty_attribute_clears()
    {
        Assert.Null(IdentityValues.FromDirectory(new LdapPerson("a@example.test", "A", null), new IdentityMapping(), Directory));

        var values = IdentityValues.FromDirectory(Person(new() { ["mail"] = ["not-an-address"] }), new IdentityMapping(), Directory)!;

        Assert.Equal(new IdentityValue(null), values.DisplayName);
        Assert.Equal(new IdentityValue(null), values.PrincipalName);
        // An unusable address is left alone rather than clearing a good one.
        Assert.Null(values.Email);
        Assert.Empty(values.OtherEmails!);
    }

    [Fact]
    public void Several_names_take_the_first_with_a_value_and_switched_off_fields_arent_read()
    {
        var mapping = new IdentityMapping { DisplayName = "nickname, displayName", NotSynced = ["Email"] };
        var values = IdentityValues.FromDirectory(Person(new() { ["displayName"] = ["Ann\nExample\u0007 "], ["mail"] = ["ann@example.test"] }), mapping, Directory)!;

        Assert.Equal("Ann Example", values.DisplayName!.Value);
        Assert.Null(values.Email);
        Assert.Null(mapping.Names(IdentityField.Email, Directory));
    }

    [Fact]
    public void Entra_principal_names_fall_back_to_preferred_username_and_untrusted_providers_give_only_a_display_name()
    {
        var claims = Claims(new { name = "Ann", preferred_username = "ann@corp.example", email = "ann.mail@corp.example", mail_alt = AltMails });
        var mapping = new IdentityMapping { OtherEmails = ["mail_alt"] };

        var vouched = IdentityValues.FromClaims(claims, mapping, Entra, identifiersVouched: true, trustedEmail: "ann.mail@corp.example");
        var unvouched = IdentityValues.FromClaims(claims, mapping, Generic, identifiersVouched: false, trustedEmail: null);

        Assert.Equal(("Ann", "ann@corp.example", "ann.mail@corp.example"), (vouched.DisplayName!.Value, vouched.PrincipalName!.Value, vouched.Email!.Value));
        Assert.Equal(["ann.alt@corp.example"], vouched.OtherEmails);
        Assert.Equal("Ann", unvouched.DisplayName!.Value);
        Assert.Null(unvouched.PrincipalName);
        Assert.Null(unvouched.Email);
        Assert.Null(unvouched.OtherEmails);
    }

    [Fact]
    public void The_standard_email_claim_only_counts_when_the_provider_vouches_for_that_address()
    {
        var claims = Claims(new { email = "unverified@example.test", work_mail = "work@example.test" });

        var standard = IdentityValues.FromClaims(claims, new IdentityMapping(), Generic, identifiersVouched: true, trustedEmail: null);
        var custom = IdentityValues.FromClaims(claims, new IdentityMapping { Email = "work_mail" }, Generic, identifiersVouched: true, trustedEmail: null);

        Assert.Null(standard.Email);
        Assert.Equal("work@example.test", custom.Email!.Value);
    }

    [Fact]
    public void Graph_other_mails_count_only_for_entra_and_only_when_graph_answered()
    {
        var claims = Claims(new { name = "Ann" });
        var mapping = new IdentityMapping { GraphOtherMails = true };

        Assert.Equal(["graph@example.test"], IdentityValues.FromClaims(claims, mapping, Entra, true, null, ["Graph@Example.Test"]).OtherEmails);
        Assert.Null(IdentityValues.FromClaims(claims, mapping, Entra, true, null, graphOtherMails: null).OtherEmails);
        Assert.Null(mapping.Names(IdentityField.OtherEmails, Generic));
    }

    [Fact]
    public void Only_providers_that_vouch_for_names_manage_them_so_a_later_vouching_source_wins()
    {
        OidcProviderSettings Settings(bool trust = false) => new() { TrustUsernames = trust };
        IdentitySource Source(string id, OidcProviderSettings settings) => IdentitySources.ForProvider(OidcPresets.Find(id)!, settings);
        static ExternalLogin Link(string provider, bool vouched = false) => new() { Provider = provider, Issuer = "https://idp", Subject = "s", IdentifiersVouched = vouched };
        var sources = new IdentitySources([Source("entra", Settings()), Source("keycloak", Settings()), Source("generic", Settings())]);
        var trusting = new IdentitySources([Source("generic", Settings(trust: true))]);

        var genericOnly = UserIdentity.ManagedFields([Link("generic")], sources);
        var guestAndKeycloak = UserIdentity.ManagedFields([Link("entra", vouched: false), Link("keycloak")], sources);
        var member = UserIdentity.ManagedFields([Link("entra", vouched: true), Link("keycloak")], sources);

        Assert.Equal([IdentityField.DisplayName], genericOnly.Keys);
        Assert.Contains(IdentityField.Email, UserIdentity.ManagedFields([Link("generic")], trusting).Keys);
        Assert.Equal("entra", guestAndKeycloak[IdentityField.DisplayName].SourceKey);
        Assert.Equal("keycloak", guestAndKeycloak[IdentityField.Email].SourceKey);
        Assert.Equal("keycloak", guestAndKeycloak[IdentityField.PrincipalName].SourceKey);
        Assert.Equal("entra", member[IdentityField.Email].SourceKey);

        // With only the signed ID token, Graph's addresses aren't read, so they don't make the field Entra's.
        var graph = new OidcProviderSettings { Attributes = new() { GraphOtherMails = true } };
        var tokenOnly = new OidcProviderSettings { Attributes = new() { GraphOtherMails = true }, IdTokenOnly = true };
        Assert.Contains(IdentityField.OtherEmails, UserIdentity.ManagedFields([Link("entra", vouched: true)], new IdentitySources([Source("entra", graph)])).Keys);
        Assert.DoesNotContain(IdentityField.OtherEmails, UserIdentity.ManagedFields([Link("entra", vouched: true)], new IdentitySources([Source("entra", tokenOnly)])).Keys);
    }

    [Fact]
    public void An_unverified_standard_email_claim_never_counts_wherever_it_is_in_the_mapping()
    {
        var fallback = new IdentityMapping { Email = "email, work_mail", OtherEmails = ["email", "alt_mails"] };
        var both = Claims(new { email = "unverified@example.test", work_mail = "work@example.test", alt_mails = AltMails });
        var onlyUnverified = Claims(new { email = "unverified@example.test" });

        var skipped = IdentityValues.FromClaims(both, fallback, Generic, identifiersVouched: true, trustedEmail: null);
        var leftAlone = IdentityValues.FromClaims(onlyUnverified, fallback, Generic, identifiersVouched: true, trustedEmail: null);
        var verified = IdentityValues.FromClaims(both, fallback, Generic, identifiersVouched: true, trustedEmail: "unverified@example.test");

        Assert.Equal("work@example.test", skipped.Email!.Value);
        Assert.Equal(["ann.alt@corp.example"], skipped.OtherEmails);
        // Nothing usable: the address isn't cleared either.
        Assert.Null(leftAlone.Email);
        Assert.Equal("unverified@example.test", verified.Email!.Value);
        Assert.Contains("unverified@example.test", verified.OtherEmails!);
    }

    [Fact]
    public void Claim_names_keep_their_case_while_ldap_attribute_names_ignore_it()
    {
        var claims = Claims(new Dictionary<string, object> { ["Name"] = "Upper Name" });
        var values = IdentityValues.FromClaims(claims, new IdentityMapping { DisplayName = "name, Name" }, Generic, identifiersVouched: false, trustedEmail: null);
        var oidc = new IdentityMapping { OtherEmails = ["alt", "Alt"] };
        var ldap = new IdentityMapping { OtherEmails = ["mail", "Mail"] };

        Assert.Null(oidc.Normalize(directory: false));
        Assert.Null(ldap.Normalize(directory: true));

        Assert.Equal("Upper Name", values.DisplayName!.Value);
        Assert.Equal(["alt", "Alt"], oidc.OtherEmails);
        Assert.Equal(["mail"], ldap.OtherEmails);
    }

    [Theory]
    [InlineData("otherMailbox", true, null)]
    [InlineData("ms-Mcs-AdmPwd", true, "can't be used")]
    [InlineData("unicodePwd", true, "can't be used")]
    [InlineData("userPassword", true, "can't be used")]
    [InlineData("mail=x", true, "can't be used")]
    [InlineData("http://schemas.example/claims/upn", false, null)]
    [InlineData("access_token", false, "can't be used")]
    public void Names_that_could_hold_secrets_or_arent_names_are_refused(string name, bool directory, string? problem)
    {
        var mapping = new IdentityMapping { DisplayName = name };

        var result = mapping.Normalize(directory);

        if (problem is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Contains(problem, result, StringComparison.Ordinal);
        }
    }

    private static LdapPerson Person(Dictionary<string, string[]> values) =>
        new(null, null, null, Values: new Dictionary<string, string[]>(values, StringComparer.OrdinalIgnoreCase));

    private static JsonElement Claims(object value) => JsonSerializer.SerializeToElement(value);
}
