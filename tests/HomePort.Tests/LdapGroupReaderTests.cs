using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;

namespace HomePort.Tests;

/// <summary>
/// How a person's directory groups are read (<see cref="LdapGroupReader"/>), against a stand-in for the directory's
/// searches: anything that could leave the list incomplete makes it unreadable or truncated, never a partial list.
/// </summary>
public sealed class LdapGroupReaderTests
{
    private const string Base = "OU=People,DC=corp,DC=test";
    private const string PersonDn = "CN=Pia,OU=People,DC=corp,DC=test";
    private const string DomainUsersDn = "CN=Domain Users,CN=Users,DC=corp,DC=test";

    // S-1-5-21-1-2-3-1105: revision 1, five sub-authorities, authority 5, then 21, 1, 2, 3 and the RID, little-endian.
    private static readonly byte[] PersonSid = Sid(1105);

    [Fact]
    public void Without_a_search_base_nothing_counts_as_read()
    {
        var directory = new Directory();
        var person = Person("uid=pia,ou=people,o=corp", memberOf: ["cn=staff,ou=groups,o=corp"], primaryGroupId: null, withSid: false);

        Assert.Null(LdapGroupReader.Read(person, "", new LdapGroupQuery(Nested: false), "openLdap", directory.Search));
        Assert.Null(LdapGroupReader.Read(person, "  ", new LdapGroupQuery(Nested: false), "openLdap", directory.Search));
        Assert.Empty(directory.Searches);

        // Active Directory searches the person's own domain, so a full-DN sign-in without a base DN still reads groups.
        Assert.NotNull(LdapGroupReader.Read(Person(PersonDn), "", new LdapGroupQuery(Nested: false), "activeDirectory", directory.Search));
        Assert.All(directory.Searches, s => Assert.Equal("DC=corp,DC=test", s.Base));
    }

    [Fact]
    public void A_search_answered_with_references_or_failing_is_unreadable_and_one_over_the_limit_is_truncated()
    {
        var withReferences = new Directory { Listing = new LdapSearchResult([Group("CN=Staff,OU=Groups,DC=corp,DC=test", "Staff")], HasReferences: true) };
        Assert.Null(LdapGroupReader.Read(Person(PersonDn), Base, new LdapGroupQuery(false), "activeDirectory", withReferences.Search));

        var failing = new Directory { Listing = null };
        Assert.Null(LdapGroupReader.Read(Person(PersonDn), Base, new LdapGroupQuery(false), "activeDirectory", failing.Search));

        var full = new Directory { Listing = new LdapSearchResult([Group("CN=Staff,OU=Groups,DC=corp,DC=test", "Staff")], SizeLimitHit: true) };
        Assert.True(LdapGroupReader.Read(Person(PersonDn), Base, new LdapGroupQuery(false), "activeDirectory", full.Search)!.Truncated);
    }

    [Fact]
    public void Groups_only_memberOf_names_are_read_for_their_names_or_the_list_is_unreadable()
    {
        const string Vpn = "CN=VPN Users,OU=Elsewhere,DC=other,DC=test";
        var directory = new Directory();
        directory.Entries[Vpn] = Group(Vpn, "VPN Users", "vpn-users");

        var groups = LdapGroupReader.Read(Person(PersonDn, memberOf: [Vpn]), Base, new LdapGroupQuery(false), "activeDirectory", directory.Search)!;
        var vpn = Assert.Single(groups.Items, g => g.Dn == Vpn);
        Assert.True(DirectoryGroupMapper.Matches(@"CORP\vpn-users", vpn));
        Assert.Contains(directory.Searches, s => s.BaseOnly && s.Base == Vpn);

        // A group the lookup account can't read leaves the list incomplete.
        Assert.Null(LdapGroupReader.Read(Person(PersonDn, memberOf: [Vpn, "CN=Hidden,DC=other,DC=test"]), Base, new LdapGroupQuery(false), "activeDirectory", directory.Search));

        // Too many to read one by one: truncated, never guessed.
        string[] many = [.. Enumerable.Range(0, LdapGroupReader.MaxNameReads + 1).Select(i => $"CN=G{i},OU=Elsewhere,DC=other,DC=test")];
        Assert.True(LdapGroupReader.Read(Person(PersonDn, memberOf: many), Base, new LdapGroupQuery(false), "activeDirectory", new Directory().Search)!.Truncated);
    }

    [Fact]
    public void The_Active_Directory_primary_group_counts_with_its_parents_when_nested()
    {
        var directory = new Directory();
        directory.Ancestors[DomainUsersDn] = [Group("CN=Everyone Staff,OU=Groups,DC=corp,DC=test", "Everyone Staff")];
        var person = Person(PersonDn);

        var direct = LdapGroupReader.Read(person, Base, new LdapGroupQuery(Nested: false), "activeDirectory", directory.Search)!;
        Assert.Equal(["Domain Users"], direct.Items.Select(DirectoryGroupMapper.NameOf));
        Assert.Contains(directory.Searches, s => s.Filter == $"(objectSid={LdapGroupReader.EscapeBinary(Sid(513))})");

        var nested = LdapGroupReader.Read(person, Base, new LdapGroupQuery(Nested: true), "activeDirectory", directory.Search)!;
        Assert.Equal(["Domain Users", "Everyone Staff"], nested.Items.Select(DirectoryGroupMapper.NameOf));
        Assert.Contains(directory.Searches, s => s.Filter == $"(&(objectClass=group)(member:{LdapFilter.InChainRule}:={DomainUsersDn}))");

        // A primary group that can't be found, a person without a readable SID or primaryGroupID (every AD user has one,
        // so the lookup account may not read it), or a primary group whose names are hidden: unreadable.
        Assert.Null(LdapGroupReader.Read(Person(PersonDn, primaryGroupId: "514"), Base, new LdapGroupQuery(false), "activeDirectory", directory.Search));
        Assert.Null(LdapGroupReader.Read(Person(PersonDn, withSid: false), Base, new LdapGroupQuery(false), "activeDirectory", directory.Search));
        Assert.Null(LdapGroupReader.Read(Person(PersonDn, primaryGroupId: null), Base, new LdapGroupQuery(false), "activeDirectory", directory.Search));
        var hidden = new Directory();
        hidden.BySid[LdapGroupReader.EscapeBinary(Sid(513))] = Hidden(DomainUsersDn);
        Assert.Null(LdapGroupReader.Read(Person(PersonDn), Base, new LdapGroupQuery(false), "activeDirectory", hidden.Search));

        // Other directories have no primary group.
        Assert.Empty(LdapGroupReader.Read(Person(PersonDn, primaryGroupId: null, withSid: false), Base, new LdapGroupQuery(false), "openLdap", directory.Search)!.Items);
    }

    [Fact]
    public void With_nested_groups_a_membership_in_another_domain_is_unreadable()
    {
        const string Other = "CN=Partners,OU=Groups,DC=other,DC=test";
        var directory = new Directory();
        directory.Entries[Other] = Group(Other, "Partners");
        var person = Person(PersonDn, memberOf: [Other, "CN=Staff,OU=Groups,DC=corp,DC=test"]);

        // Its parents live in the other domain, where no search here looks.
        Assert.Null(LdapGroupReader.Read(person, Base, new LdapGroupQuery(Nested: true), "activeDirectory", directory.Search));
        Assert.NotNull(LdapGroupReader.Read(Person(PersonDn, memberOf: ["CN=Staff,OU=Groups,DC=corp,DC=test"]), Base, new LdapGroupQuery(Nested: true), "activeDirectory", WithStaff(directory).Search));

        // Direct membership only: the group itself is all that counts, and it's read for its names.
        Assert.Contains(LdapGroupReader.Read(person, Base, new LdapGroupQuery(Nested: false), "activeDirectory", WithStaff(directory).Search)!.Items, g => g.Dn == Other);
    }

    private static Directory WithStaff(Directory directory)
    {
        directory.Entries["CN=Staff,OU=Groups,DC=corp,DC=test"] = Group("CN=Staff,OU=Groups,DC=corp,DC=test", "Staff");
        return directory;
    }

    [Fact]
    public void A_memberOf_list_sent_in_ranges_is_unreadable()
    {
        // Active Directory sends a long memberOf as "memberOf;range=0-1499", leaving plain memberOf empty.
        var person = new LdapEntry(PersonDn, new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["memberOf"] = [],
            ["memberOf;range=0-1499"] = ["CN=Staff,OU=Groups,DC=corp,DC=test"],
            ["primaryGroupID"] = ["513"],
        }, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["objectSid"] = PersonSid });

        Assert.Null(LdapGroupReader.Read(person, Base, new LdapGroupQuery(false), "activeDirectory", new Directory().Search));

        // A group entry a search returns with a ranged attribute isn't whole either.
        var ranged = new LdapEntry("CN=Big,OU=Groups,DC=corp,DC=test", new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["cn"] = ["Big"],
            ["member;range=0-1499"] = [PersonDn],
        });
        Assert.Null(LdapGroupReader.Read(Person(PersonDn), Base, new LdapGroupQuery(false), "activeDirectory", new Directory { Listing = new LdapSearchResult([ranged]) }.Search));
        Assert.True(LdapGroupReader.IsRanged("MEMBEROF;Range=1500-*"));
        Assert.False(LdapGroupReader.IsRanged("memberOf"));
    }

    [Fact]
    public void A_memberOf_group_read_without_any_names_is_unreadable()
    {
        const string Secret = "CN=Secret Team,OU=Elsewhere,DC=other,DC=test";
        var directory = new Directory();
        directory.Entries[Secret] = Hidden(Secret);

        Assert.Null(LdapGroupReader.Read(Person(PersonDn, memberOf: [Secret]), Base, new LdapGroupQuery(false), "activeDirectory", directory.Search));
    }

    private static byte[] Sid(uint rid) => [1, 5, 0, 0, 0, 0, 0, 5, 21, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, .. BitConverter.GetBytes(rid)];

    // As Active Directory returns a user: primaryGroupID 513 (Domain Users) and their own objectSid.
    private static LdapEntry Person(string dn, string[]? memberOf = null, string? primaryGroupId = "513", bool withSid = true) =>
        new(dn,
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["memberOf"] = memberOf ?? [], ["primaryGroupID"] = primaryGroupId is null ? [] : [primaryGroupId] },
            withSid ? new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["objectSid"] = PersonSid } : null);

    private static LdapEntry Group(string dn, string cn, string? sam = null) =>
        new(dn, new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["cn"] = [cn], ["sAMAccountName"] = [sam ?? cn] });

    // An entry the lookup account may see but whose names its permissions hide.
    private static LdapEntry Hidden(string dn) => new(dn, new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["cn"] = [], ["sAMAccountName"] = [] });

    /// <summary>Answers the reader's searches from what a test put in it, and records them.</summary>
    private sealed class Directory
    {
        public LdapSearchResult? Listing { get; init; } = new([]);

        public Dictionary<string, LdapEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        // Domain Users answers for RID 513, as in every domain.
        public Dictionary<string, LdapEntry> BySid { get; } = new() { [LdapGroupReader.EscapeBinary(Sid(513))] = Group(DomainUsersDn, "Domain Users") };

        public Dictionary<string, LdapEntry[]> Ancestors { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<LdapSearch> Searches { get; } = [];

        public LdapSearchResult? Search(LdapSearch search)
        {
            Searches.Add(search);
            if (search.BaseOnly)
            {
                return Entries.TryGetValue(search.Base, out var entry) ? new LdapSearchResult([entry]) : null;
            }

            if (search.Filter.StartsWith("(objectSid=", StringComparison.Ordinal))
            {
                return new LdapSearchResult(BySid.TryGetValue(search.Filter["(objectSid=".Length..^1], out var group) ? [group] : []);
            }

            if (search.Filter.Contains(LdapFilter.InChainRule, StringComparison.Ordinal) && !search.Filter.Contains(PersonDn, StringComparison.Ordinal))
            {
                var dn = search.Filter[(search.Filter.IndexOf(":=", StringComparison.Ordinal) + 2)..^2];
                return new LdapSearchResult(Ancestors.TryGetValue(dn, out var parents) ? parents : []);
            }

            return Listing;
        }
    }
}
