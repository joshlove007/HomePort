using System.Security.Cryptography;
using HomePort.Web.Dock;
using HomePort.Web.Hosting;

namespace HomePort.Tests;

public sealed class PublicSuffixListTests
{
    // Pinned in src/HomePort.Web/Hosting/PublicSuffixes/README.md too; SHIP has the same file.
    private const string Sha256 = "7ecd6f01abce58910eafb7c4c6995ef2110c2bb1c492e25744cc0c9f4546d041";

    private static readonly DateOnly Listed = new(2026, 12, 23);

    [Fact]
    public void The_list_is_the_pinned_file_unchanged()
    {
        using var stream = typeof(PublicSuffixList).Assembly.GetManifestResourceStream(PublicSuffixList.ResourceName)!;

        Assert.Equal(Sha256, Convert.ToHexStringLower(SHA256.HashData(stream)));
        // The two belong together: a new file has a new date.
        Assert.Equal(new DateOnly(2026, 12, 23), PublicSuffixList.Date);
    }

    [Fact]
    public void The_list_is_whole()
    {
        using var reader = new StreamReader(typeof(PublicSuffixList).Assembly.GetManifestResourceStream(PublicSuffixList.ResourceName)!);
        var text = reader.ReadToEnd();

        Assert.Contains("// ===END ICANN DOMAINS===", text, StringComparison.Ordinal);
        Assert.Contains("// ===END PRIVATE DOMAINS===", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ship.example.com", "example.com")]
    [InlineData("a.b.example.co.uk", "example.co.uk")]
    [InlineData("SHIP.Example.COM", "example.com")]
    // The private section: strangers have names there.
    [InlineData("ship.example.duckdns.org", "example.duckdns.org")]
    [InlineData("ship.example.synology.me", "example.synology.me")]
    [InlineData("example.github.io", "example.github.io")]
    // A public suffix itself, and one label.
    [InlineData("com", null)]
    [InlineData("co.uk", null)]
    [InlineData("duckdns.org", null)]
    [InlineData("localhost", null)]
    // *.ck and !www.ck.
    [InlineData("anything.ck", null)]
    [InlineData("ship.example.anything.ck", "example.anything.ck")]
    [InlineData("www.ck", "www.ck")]
    [InlineData("ship.www.ck", "www.ck")]
    // Endings the list doesn't have, and one it does.
    [InlineData("ship.lan", "ship.lan")]
    [InlineData("ship.example.lan", "example.lan")]
    [InlineData("ship.home.arpa", "ship.home.arpa")]
    [InlineData("home.arpa", null)]
    // Names in other scripts, either way they're written.
    [InlineData("ship.b\u00fccher.example", "xn--bcher-kva.example")]
    [InlineData("ship.\u98df\u72ee.\u516c\u53f8.cn", "xn--85x722f.xn--55qx5d.cn")]
    [InlineData("xn--55qx5d.cn", null)]
    // A trailing dot makes it another name.
    [InlineData("ship.example.com.", "example.com.")]
    [InlineData("192.168.1.10", null)]
    [InlineData("[2001:db8::1]", null)]
    [InlineData("ship..example.com", null)]
    [InlineData(".example.com", null)]
    [InlineData("exa mple.com", null)]
    [InlineData("ship.lab.localhost", "lab.localhost")]
    [InlineData("a.eu.ngrok.io", "a.eu.ngrok.io")]
    [InlineData("b.kawasaki.jp", null)]
    [InlineData("a.b.kawasaki.jp", "a.b.kawasaki.jp")]
    [InlineData("www.city.kawasaki.jp", "city.kawasaki.jp")]
    [InlineData(".", null)]
    [InlineData("", null)]
    public void The_registrable_domain_is_one_label_under_the_public_suffix(string host, string? expected) =>
        Assert.Equal(expected, PublicSuffixList.Default.RegistrableDomain(host));

    [Theory]
    [InlineData("homepage.example.com", "ship.example.com", true)]
    [InlineData("example.com", "ship.example.com", true)]
    [InlineData("homepage.example.com", "ship.example.net", false)]
    [InlineData("homepage.example.com", "ship.example.com.", false)]
    [InlineData("one.github.io", "two.github.io", false)]
    [InlineData("github.io", "one.github.io", false)]
    [InlineData("github.io", "github.io", true)]
    [InlineData("homepage.lan", "ship.lan", false)]
    [InlineData("homepage.example.lan", "ship.example.lan", true)]
    [InlineData("homepage.home.arpa", "ship.home.arpa", false)]
    [InlineData("localhost", "localhost", true)]
    [InlineData("homepage.localhost", "ship.localhost", false)]
    [InlineData("192.168.1.10", "192.168.1.10", true)]
    [InlineData("192.168.1.10", "192.168.1.11", false)]
    [InlineData("[::1]", "::1", true)]
    [InlineData("10.example.com", "192.168.1.10", false)]
    public void One_site_is_one_registrable_domain_or_the_same_host(string a, string b, bool same)
    {
        Assert.Equal(same, PublicSuffixList.Default.SameSite(a, b));
        Assert.Equal(same, PublicSuffixList.Default.SameSite(b, a));
    }

    [Theory]
    [InlineData("duckdns.org", true)]
    [InlineData("co.uk.", true)]
    [InlineData("example.com", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("", false)]
    public void Public_suffixes_are_names_strangers_share(string domain, bool suffix) =>
        Assert.Equal(suffix, PublicSuffixList.Default.IsSuffix(domain));

    [Theory]
    [InlineData("2026-12-23", "2026-12-23", "Current")]
    [InlineData("2026-12-23", "2026-12-01", "Current")]
    [InlineData("2026-12-23", "2027-06-20", "Current")]
    [InlineData("2026-12-23", "2027-06-21", "Old")]
    [InlineData("2026-12-23", "2027-12-22", "Old")]
    [InlineData("2026-12-23", "2027-12-23", "Old")]
    [InlineData("2026-12-23", "2027-12-24", "Outdated")]
    [InlineData(null, "2026-12-23", "Outdated")]
    public void A_list_is_old_from_180_days_and_outdated_after_365_or_without_a_date(string? date, string today, string age)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;

        Assert.Equal(age, PublicSuffixList.AgeOf(date is null ? null : DateOnly.Parse(date, culture), DateOnly.Parse(today, culture)).ToString());
    }

    // SHIP tests the same pairs: the two apps must agree.
    [Theory]
    [InlineData("https://home.example.com:8443", "https://ship.example.com/", true)]
    [InlineData("https://example.com", "https://ship.example.com", true)]
    [InlineData("https://home.lab.example.com", "https://ship.example.com", true)]
    [InlineData("https://home.example.co.uk", "https://ship.example.co.uk", true)]
    [InlineData("https://unrelated.co.uk", "https://ship.example.co.uk", false)]
    [InlineData("https://co.uk", "https://ship.co.uk", false)]
    [InlineData("https://home.lab.localhost", "https://ship.lab.localhost", true)]
    [InlineData("https://alice.duckdns.org", "https://bob.duckdns.org", false)]
    [InlineData("https://home.alice.duckdns.org", "https://ship.alice.duckdns.org", true)]
    [InlineData("https://alice.gitlab.io", "https://bob.gitlab.io", false)]
    [InlineData("https://alice.uk.com", "https://bob.uk.com", false)]
    [InlineData("https://a.eu.ngrok.io", "https://b.eu.ngrok.io", false)]
    [InlineData("https://one.azurewebsites.net", "https://ship.azurewebsites.net", false)]
    [InlineData("https://one.westus.cloudapp.azure.com", "https://ship.eastus.cloudapp.azure.com", true)]
    [InlineData("https://a.b.kawasaki.jp", "https://c.b.kawasaki.jp", false)]
    [InlineData("https://a.city.kawasaki.jp", "https://b.city.kawasaki.jp", true)]
    [InlineData("https://home.example.com.", "https://ship.example.com", false)]
    [InlineData("https://home.example.com.", "https://ship.example.com.", false)]
    [InlineData("http://home.example.com", "https://ship.example.com/", false)]
    [InlineData("http://home.example.com", "http://ship.example.com/", false)]
    [InlineData("https://192.0.2.10", "https://192.0.2.10:8443", false)]
    [InlineData("https://[2001:db8::1]", "https://[2001:db8::1]:8443", false)]
    [InlineData("https://home", "https://home:8443", false)]
    [InlineData("https://github.io", "https://github.io:8443", false)]
    [InlineData("https://192.168.1.10", "https://192.168.1.10.", false)]
    [InlineData("https://xn--bcher-kva.example", "https://shop.b\u00fccher.example", true)]
    public void The_same_pairs_are_one_site_as_in_SHIP(string host, string app, bool same) =>
        Assert.Equal(same, DockSites.ForDocking(new Uri(app), new Uri(host), Listed, Listed) == DockSite.Same);

    // What browsers do: status, badges and the request header go by this, whatever the docking question says.
    [Theory]
    [InlineData("https://home.example.com.", "https://ship.example.com.", "NoDomain")]
    [InlineData("http://home.example.com", "http://ship.example.com", "NotHttps")]
    [InlineData("https://192.0.2.10", "https://192.0.2.10:8443", "NoDomain")]
    [InlineData("https://home", "https://home:8443", "NoDomain")]
    [InlineData("https://github.io", "https://github.io:8443", "NoDomain")]
    public void Browsers_say_one_site_where_docking_still_asks(string host, string app, string answer)
    {
        Assert.True(DockSites.SameSite(new Uri(host), new Uri(app)));
        Assert.Equal(answer, DockSites.ForDocking(new Uri(app), new Uri(host), Listed, Listed).ToString());
    }

    [Fact]
    public void An_old_list_warns_and_an_outdated_one_only_makes_docking_ask()
    {
        var (app, host) = (new Uri("https://ship.example.com"), new Uri("https://home.example.com"));

        Assert.Null(DockSites.ListWarning(Listed, Listed.AddDays(179)));
        Assert.Contains("getting old", DockSites.ListWarning(Listed, Listed.AddDays(180)), StringComparison.Ordinal);
        Assert.Contains("getting old", DockSites.ListWarning(Listed, Listed.AddDays(365)), StringComparison.Ordinal);
        Assert.Contains("out of date", DockSites.ListWarning(Listed, Listed.AddDays(366)), StringComparison.Ordinal);
        Assert.Contains("out of date", DockSites.ListWarning(null, Listed), StringComparison.Ordinal);

        Assert.Equal(DockSite.Same, DockSites.ForDocking(app, host, Listed, Listed.AddDays(365)));
        Assert.Equal(DockSite.Unknown, DockSites.ForDocking(app, host, Listed, Listed.AddDays(366)));
        Assert.Equal(DockSite.Unknown, DockSites.ForDocking(app, host, null, Listed));
        // Two sites are two sites, however old the list is.
        Assert.Equal(DockSite.Different, DockSites.ForDocking(new Uri("https://ship.example.net"), host, Listed, Listed.AddDays(366)));
    }

    [Theory]
    [InlineData("alice.duckdns.org", "bob.duckdns.org", "duckdns.org")]
    [InlineData("home.alice.duckdns.org", "ship.alice.duckdns.org", null)]
    [InlineData("home.example.com", "ship.example.com", null)]
    [InlineData("one.com", "two.com", null)]
    [InlineData("alice.duckdns.org", "alice.duckdns.org", null)]
    [InlineData("alice.duckdns.org", "ship.example.com", null)]
    [InlineData("192.168.1.10", "192.168.1.11", null)]
    [InlineData("localhost", "ship.example.com", null)]
    public void The_shared_name_both_sit_under_is_named(string a, string b, string? parent) =>
        Assert.Equal(parent, PublicSuffixList.Default.SharedParent(a, b));

    [Fact]
    public void The_longest_rule_wins_and_an_exception_beats_it()
    {
        var list = PublicSuffixList.Parse(new StringReader("// a comment\n\ntest\n*.wild.test and a remark\n!mine.wild.test\r\ndeep.a.wild.test\n"));

        Assert.Equal("example.test", list.RegistrableDomain("a.example.test"));
        Assert.Equal("wild.test", list.RegistrableDomain("wild.test"));
        Assert.Null(list.RegistrableDomain("a.wild.test"));
        Assert.Equal("b.a.wild.test", list.RegistrableDomain("c.b.a.wild.test"));
        Assert.Equal("c.deep.a.wild.test", list.RegistrableDomain("d.c.deep.a.wild.test"));
        Assert.Equal("mine.wild.test", list.RegistrableDomain("a.mine.wild.test"));
    }

    [Theory]
    [InlineData("a.*.test")]
    [InlineData("*")]
    [InlineData("!")]
    [InlineData("a..test")]
    [InlineData("<html>/")]
    public void A_rule_it_does_not_know_is_an_error(string rule) =>
        Assert.Throws<FormatException>(() => PublicSuffixList.Parse(new StringReader("test\n" + rule + "\n")));
}
