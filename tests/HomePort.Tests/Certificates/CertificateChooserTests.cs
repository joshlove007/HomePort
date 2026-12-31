using HomePort.Web.Certificates;

namespace HomePort.Tests.Certificates;

/// <summary>Which certificate a name uses (docs/certificates.md), and the names themselves.</summary>
public sealed class CertificateChooserTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void The_rules_decide_in_order()
    {
        var wildcard = Servable("wildcard", 60, "*.example.com");
        var longer = Servable("longer", 80, "*.example.com");
        var exact = Servable("exact", 20, "app.example.com");
        var byHand = Servable("by-hand", 5, "*.example.com") with { ByHand = true };

        Check("wildcard", ChoiceReason.OnlyOne, wildcard);
        Check("longer", ChoiceReason.LastsLongest, wildcard, longer);
        Check("exact", ChoiceReason.ExactName, wildcard, longer, exact);
        Check("by-hand", ChoiceReason.ByHand, wildcard, longer, exact, byHand);

        var preferred = Choose([wildcard, longer, exact, byHand], fallback: "longer");
        Assert.Equal(("longer", ChoiceReason.Default), (preferred.Id, preferred.Reason));
        var chosen = Choose([wildcard, longer, exact, byHand], chosen: "wildcard", fallback: "longer");
        Assert.Equal(("wildcard", ChoiceReason.Chosen, false), (chosen.Id, chosen.Reason, chosen.Overruled));

        static void Check(string id, ChoiceReason reason, params ServableCertificate[] certificates)
        {
            // Whatever order they're stored in.
            foreach (var order in new[] { certificates, [.. certificates.Reverse()] })
            {
                var choice = Choose(order);
                Assert.Equal((id, reason), (choice.Id, choice.Reason));
            }
        }
    }

    [Fact]
    public void A_valid_certificate_beats_an_expired_one_even_one_an_admin_chose()
    {
        var expired = Servable("expired", -1, "app.example.com") with { ByHand = true };
        var valid = Servable("valid", 10, "*.example.com");

        var choice = Choose([expired, valid], chosen: "expired", fallback: "expired");
        Assert.Equal(("valid", ChoiceReason.OnlyOne, true), (choice.Id, choice.Reason, choice.Overruled));

        // Nothing valid: the expired one is better than none.
        var alone = Choose([expired]);
        Assert.Equal(("expired", ChoiceReason.NothingValid), (alone.Id, alone.Reason));

        // The very second it ends, and one that hasn't started.
        Assert.False(CertificateChooser.IsValid(Version(0, "a.example.com"), Now));
        var early = Version(10, "a.example.com");
        early.NotBefore = Now.AddSeconds(1);
        Assert.False(CertificateChooser.IsValid(early, Now));
    }

    [Fact]
    public void An_admins_choice_wins_again_by_itself_once_it_is_valid()
    {
        var chosen = Servable("chosen", 10, "app.example.com");
        var other = Servable("other", 60, "*.example.com") with { ByHand = true };
        Assert.Equal("chosen", At(Now).Id);
        Assert.Equal(("other", true), (At(Now.AddDays(11)).Id, At(Now.AddDays(11)).Overruled));

        // Renewed: nobody has to choose it again.
        chosen = Servable("chosen", 90, "app.example.com");
        Assert.Equal(("chosen", ChoiceReason.Chosen, false), (At(Now.AddDays(11)).Id, At(Now.AddDays(11)).Reason, At(Now.AddDays(11)).Overruled));

        CertificateChoice At(DateTime now) => CertificateChooser.Choose("app.example.com", [chosen, other], "chosen", null, now);
    }

    [Fact]
    public void The_previous_one_steps_in_only_when_the_current_one_cannot_be_used()
    {
        var both = new ServableCertificate("one", true, Version(50, "app.example.com"), Version(5, "app.example.com"));
        Assert.False(Choose([both]).IsPrevious);
        Assert.True(Choose([both with { Current = null }]).IsPrevious);
        Assert.True(Choose([both with { Current = Version(-1, "app.example.com") }]).IsPrevious);
        Assert.False(Choose([both with { Current = Version(-1, "app.example.com"), Previous = Version(-5, "app.example.com") }]).IsPrevious);

        // The current one no longer has the name.
        Assert.True(Choose([both with { Current = Version(50, "other.example.com") }]).IsPrevious);
    }

    [Theory]
    [InlineData("*.example.com", "app.example.com", true)]
    [InlineData("*.example.com", "example.com", false)]
    [InlineData("*.example.com", "a.b.example.com", false)]
    [InlineData("*.example.com", "badexample.com", false)]
    [InlineData("*.example.com", "*.example.com", true)]
    [InlineData("*.com", "*.example.com", false)]
    [InlineData("example.com", "app.example.com", false)]
    [InlineData("example.com", "example.com", true)]
    public void A_wildcard_covers_one_label(string pattern, string host, bool covers) => Assert.Equal(covers, CertificateNames.Covers(pattern, host));

    [Fact]
    public void Typed_names_are_tidied_or_refused()
    {
        var (names, problem) = CertificateNames.Parse(" *.Example.com, example.com.\nbücher.example.com EXAMPLE.com ");
        Assert.Null(problem);
        Assert.Equal(["*.example.com", "example.com", "xn--bcher-kva.example.com"], names);

        foreach (var bad in new[] { "https://example.com", "example.com:443", "192.168.1.5", "app.*.example.com", "a*.example.com", "*", "*.", ".example.com", "exa mple/..", "-a.example.com", "::1", "" })
        {
            Assert.NotNull(CertificateNames.Parse(bad).Problem);
        }

        Assert.NotNull(CertificateNames.Parse(string.Join(' ', Enumerable.Range(0, CertificateNames.MaxRequested + 1).Select(i => $"a{i}.example.com"))).Problem);
    }

    [Theory]
    [InlineData("wildcard", true)]
    [InlineData("0-a", true)]
    [InlineData("", false)]
    [InlineData("-a", false)]
    [InlineData("A", false)]
    [InlineData("../keys", false)]
    [InlineData("a/b", false)]
    [InlineData("a.b", false)]
    [InlineData("a\n", false)]
    [InlineData("ä", false)]
    public void Ids_are_plain_names(string id, bool valid) => Assert.Equal(valid, CertificateNames.IsId(id));

    [Fact]
    public void A_suggested_id_is_always_a_valid_one()
    {
        Assert.Equal("wildcard-example-com", CertificateNames.SuggestId(["*.example.com"]));
        Assert.True(CertificateNames.IsId(CertificateNames.SuggestId([new string('a', 62) + ".example.com"])));
    }

    private static CertificateChoice Choose(IEnumerable<ServableCertificate> certificates, string? chosen = null, string? fallback = null) =>
        CertificateChooser.Choose("app.example.com", certificates, chosen, fallback, Now);

    private static ServableCertificate Servable(string id, int days, params string[] names) => new(id, false, Version(days, names), null);

    private static CertificateVersion Version(int days, params string[] names) =>
        new() { File = CertificateFiles.NewName(), Names = [.. names], NotBefore = Now.AddDays(-90), NotAfter = Now.AddDays(days) };
}
