using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Auth.Oidc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Oidc;

/// <summary>
/// What a save gives or takes without the question, against what sign-in's own code then does with the same people: made-up settings,
/// one or two of them changed, and somebody in every kind of group and account.
/// Every setting of single sign-on that decides who somebody is or which group they get is changed here. Not in it: names,
/// redirects, the secret and how HomePort proves itself, signing out, rechecks and the attribute mapping (none of them gives a
/// group), the second step (its own rules), several providers at once (each is compared by itself), and following SHIP (nobody is
/// asked then, since SHIP decides). Whoever is linked already and only gets in again keeps what the account has: turning a
/// provider on is asked about as a change to who signs in.
/// The run is small and always the same. <c>HOMEPORT_RIGHTS_ROUNDS=20</c> makes it that many times longer, and
/// <c>HOMEPORT_RIGHTS_SEED=5</c> starts from other numbers. Every case is thrown away once it's checked, in a database of its own
/// in memory, without the app around it.
/// </summary>
public sealed class RightsComparisonTests : IDisposable
{
    private const int Missing = 77;

    private const string Tenant = "0a1b2c3d-0000-4000-8000-00000000abcd";

    private const string MoreGroups = "GroupMember.Read.All";

    private static readonly int[] Levels = [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User, Missing];

    private static readonly string[] DirectoryNames = ["Bosses", "Staff", "Friends"];

    private static readonly int[] Accounts = [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User];

    private static readonly int Times = Number("HOMEPORT_RIGHTS_ROUNDS", 1);

    private static readonly int SeedFrom = Number("HOMEPORT_RIGHTS_SEED", 0);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public RightsComparisonTests()
    {
        _connection.Open();
        using var db = Open();
        db.Database.EnsureCreated();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _connection.Dispose();

    private HomePortDb Open() => new(new DbContextOptionsBuilder<HomePortDb>().UseSqlite(_connection).Options);

    private static int Number(string variable, int otherwise) => int.TryParse(Environment.GetEnvironmentVariable(variable), out var number) ? number : otherwise;

    /// <summary>What a provider says about somebody in one place: the signed token, or the unsigned answer after it. Null isn't sent.</summary>
    private sealed record Answer(string[]? Groups, string[]? Roles, string? Name, string? Email, bool? Verified)
    {
        public override string ToString() => JsonSerializer.Serialize(this);
    }

    /// <param name="TooMany">Entra leaves the groups out and has to be asked for them: then they're the ones in <paramref name="UserInfo"/>.</param>
    private sealed record Person(string Account, int Level, Answer Token, Answer? UserInfo, bool TooMany)
    {
        public override string ToString() => $"{Account} at {Level}, token {Token}, userinfo {UserInfo}{(TooMany ? ", too many groups" : "")}";
    }

    [Theory]
    [InlineData("generic", 11)]
    [InlineData("keycloak", 12)]
    [InlineData("ship", 13)]
    [InlineData("entra", 14)]
    public async Task Whoever_single_sign_on_gives_admin_rights_is_asked_about(string providerId, int seed)
    {
        seed += SeedFrom;
        var random = new Random(seed);
        var preset = OidcPresets.Find(providerId)!;
        List<Group> groups;
        await using (var db = Open())
        {
            db.Users.Add(new User { Username = "keeper", GroupId = GroupLevels.Admin, Created = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
            groups = await db.Groups.AsNoTracking().ToListAsync(Ct);
        }

        // Only "raised without asking" is wrong: the question may come once too often. "Kept" counts the silent changes after which
        // somebody still gets admin rights, or this would only look at settings that give nobody any.
        var (gave, silent, kept) = (0, 0, 0);
        for (var round = 0; round < 50 * Times; round++)
        {
            var before = Settings(random, preset);
            var after = Settings(random, preset, before);
            if (OidcAdminRights.Question(Config(before), Config(after), groups) is not null)
            {
                gave++;
                continue;
            }

            silent++;
            var still = false;
            foreach (var person in People(random))
            {
                var now = await SignInAsync(preset, after, person);
                if (now is not { } level || level > GroupLevels.CoAdmin)
                {
                    continue;
                }

                still = true;
                var was = await SignInAsync(preset, before, person);
                if (person.Account == "linked" && level >= person.Level)
                {
                    continue;
                }

                // Somebody who keeps the rights the account has isn't given any.
                Assert.False(was is null || (level < was && (person.Account == "none" || level < person.Level)),
                    $"Seed {seed}, round {round}: {person} gets {level}, had {(was is null ? "no way in" : $"{was}")}.\n{Text(before)}\n{Text(after)}");
            }

            kept += still && Text(before) != Text(after) ? 1 : 0;
        }

        Assert.True(gave > 5 && silent > 5 && kept > 2, $"Seed {seed}: {gave} asked, {silent} not, and {kept} of those still give somebody admin rights.");

        static string Text((OidcSettings Shared, OidcProviderSettings Provider) s) => JsonSerializer.Serialize(s.Shared) + JsonSerializer.Serialize(s.Provider);

        OidcConfig Config((OidcSettings Shared, OidcProviderSettings Provider) s) => new(s.Shared, new Dictionary<string, OidcProviderSettings> { [providerId] = s.Provider });
    }

    private static (OidcSettings Shared, OidcProviderSettings Provider) Settings(Random random, OidcPreset preset, (OidcSettings Shared, OidcProviderSettings Provider)? from = null)
    {
        var shared = JsonSerializer.Deserialize<OidcSettings>(JsonSerializer.Serialize(from?.Shared ?? new OidcSettings { Enabled = true }))!;
        var provider = JsonSerializer.Deserialize<OidcProviderSettings>(JsonSerializer.Serialize(from?.Provider ?? new OidcProviderSettings
        {
            Enabled = true, ClientId = "homeport", TenantId = preset.IsEntra ? Tenant : string.Empty, DiscoveryUrl = preset.IsEntra ? string.Empty : "https://id.example.com/.well-known/openid-configuration",
        }))!;
        var changes = new Action[]
        {
            () => shared.Enabled = random.Next(6) > 0,
            () => provider.Enabled = random.Next(6) > 0,
            () => shared.AutoCreateUsers = random.Next(2) > 0,
            () => shared.LinkExistingUsers = random.Next(2) > 0,
            () => shared.DefaultGroupId = random.Next(3) > 0 ? null : Levels[random.Next(4)],
            () => shared.GroupClaim = random.Next(4) > 0 ? "groups" : "roles",
            () => shared.GroupMappings = Mappings(random, shared.GroupMappings),
            () => shared.GroupMappings = Mappings(random, shared.GroupMappings),
            () => shared.GroupMappingMode = Pick(random, OidcSettings.ModeFirst, OidcSettings.ModeHighest, OidcSettings.ModeLowest),
            () => shared.UpdateGroupsOnLogin = random.Next(2) > 0,
            () => provider.UpdateGroupsOnLogin = Pick(random, OidcProviderSettings.UpdateGlobal, OidcProviderSettings.UpdateGlobal, OidcProviderSettings.UpdateOn, OidcProviderSettings.UpdateOff),
            () => provider.GroupMappings = random.Next(2) > 0 ? [] : Mappings(random, provider.GroupMappings),
            () => provider.GroupClaim = random.Next(5) > 0 ? string.Empty : "roles",
            () => provider.TrustUsernames = random.Next(2) > 0,
            () => provider.LinkAdmins = random.Next(3) == 0,
            () => provider.PinnedKeys = random.Next(3) > 0 ? [] : ["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"],
            () => provider.PinnedKeys = provider.PinnedKeys.Count > 0 ? [] : ["AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"],
            () => provider.Scopes = [.. new[] { "openid", "profile", "email", "groups", MoreGroups }.Where(_ => random.Next(4) > 0)],
            () => provider.IdTokenOnly = random.Next(2) > 0,
            () => provider.ClientId = random.Next(4) > 0 ? "homeport" : "other",
        };
        if (from is null)
        {
            Array.ForEach(changes, change => change());
        }
        else
        {
            changes[random.Next(changes.Length)]();
            changes[random.Next(changes.Length)]();
        }

        return (shared, provider);
    }

    private static Dictionary<string, int> Mappings(Random random, Dictionary<string, int>? from)
    {
        var rows = (from ?? []).ToList();
        for (var i = random.Next(1, 4); i > 0; i--)
        {
            switch (random.Next(rows.Count == 0 ? 1 : 3))
            {
                case 0:
                    var key = Pick(random, "owners", "OWNERS", "/guests/owners", "D\\owners", "owners@example.com", "/owners", "staff", "friends");
                    rows.RemoveAll(row => row.Key == key);
                    rows.Insert(random.Next(rows.Count + 1), new(key, Levels[random.Next(4)]));
                    break;
                case 1:
                    rows.RemoveAt(random.Next(rows.Count));
                    break;
                default:
                    rows.Reverse();
                    break;
            }
        }

        return new(rows);
    }

    private static IEnumerable<Person> People(Random random)
    {
        foreach (var account in new[] { "none", "linked", "same name", "same email" })
        {
            foreach (var level in account == "none" ? [GroupLevels.User] : new[] { GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User })
            {
                for (var i = 0; i < 5; i++)
                {
                    yield return new(account, level, Says(random, i), random.Next(3) == 0 ? null : Says(random, 2), random.Next(4) == 0);
                }
            }
        }

        static Answer Says(Random random, int most) => new(
            random.Next(4) == 0 ? null : In(random, most), random.Next(4) == 0 ? null : In(random, most), Pick(random, "pat", "pat", "sam", null), Pick(random, "pat@example.com", "pat@example.com", "sam@example.com", null),
            random.Next(3) is var said && said == 0 ? null : said == 1);

        static string[] In(Random random, int most) => [.. Enumerable.Range(0, most).Select(_ => Pick(random, "owners", "/guests/owners", "D\\owners", "D\\owners@example.com", "/owners@example.com/staff", "staff", "friends")).Distinct()];
    }

    /// <summary>The level somebody's next sign-in leaves them at, or null when it's refused. Nothing stays behind.</summary>
    private async Task<int?> SignInAsync(OidcPreset preset, (OidcSettings Shared, OidcProviderSettings Provider) settings, Person person)
    {
        await using var db = Open();
        var (shared, provider) = settings;
        if (!shared.Enabled || !provider.Enabled)
        {
            return null;
        }

        var (issuer, scopes, claim) = (preset.IsEntra ? $"https://login.microsoftonline.com/{Tenant}/v2.0" : "https://id.example.com", preset.ScopesFor(provider), preset.GroupClaimFor(provider, shared));
        var claims = Claims(person.Token);
        // As RedeemAsync puts them together: what isn't signed wins, unless keys are pinned. Entra only answers with groups, when there are too many.
        if (!preset.IsEntra && provider.PinnedKeys.Count == 0 && person.UserInfo is { } answer)
        {
            claims = OidcFlow.Merge(claims, Claims(answer));
        }

        var identity = OidcIdentity.From(claims, claim, preset, provider);
        IReadOnlyList<string> groups = identity.Groups;
        if (preset.IsEntra && OidcIdentity.HasGroupOverage(claims, claim))
        {
            if (provider.IdTokenOnly || !scopes.Contains(MoreGroups))
            {
                return null;
            }

            groups = person.UserInfo?.Groups ?? [];
        }

        var mapped = GroupMapper.Map(groups, provider.GroupMappings is { Count: > 0 } own ? own : shared.GroupMappings ?? [], shared.GroupMappingMode);
        if (person.Account != "none")
        {
            var user = new User
            {
                Username = person.Account == "same name" ? "pat" : "someone", Email = person.Account == "same email" ? "pat@example.com" : null,
                GroupId = person.Level, IdentifiersTrusted = true, Created = DateTime.UtcNow,
            };
            db.Users.Add(user);
            if (person.Account == "linked")
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = preset.Id, Issuer = issuer, Subject = "s1", User = user, Linked = DateTime.UtcNow });
            }

            await db.SaveChangesAsync(Ct);
        }

        try
        {
            var updates = provider.ShouldUpdateGroups(shared);
            return await OidcAccounts.FindOrLinkAsync(db, shared, preset.Id, OidcConnection.IdOf(new OidcProviderSettings()), "the provider", identity, mapped, updates, provider.LinkAdmins, DateTime.UtcNow, NullLogger.Instance, Ct) is { } found
                ? await OidcAccounts.GroupAfterMappingAsync(db, shared, found, mapped, updates, Ct)
                : (await OidcAccounts.NewAccountAsync(db, shared, "the provider", identity, mapped, DateTime.UtcNow, Ct)).GroupId;
        }
        catch (OidcSignInException)
        {
            return null;
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.ExternalLogins.ExecuteDeleteAsync(Ct);
            await db.Users.Where(u => u.Username != "keeper").ExecuteDeleteAsync(Ct);
        }

        // SHIP sends groups when asked, and every provider the name and address.
        JsonElement Claims(Answer says)
        {
            var sent = new Dictionary<string, object> { ["iss"] = issuer, ["sub"] = "s1" };
            Send("tid", preset.IsEntra ? Tenant : null);
            Send("roles", says.Roles);
            Send("groups", preset.Id == OidcPresets.Ship && !scopes.Contains("groups") ? null : says.Groups);
            Send("preferred_username", scopes.Contains("profile") ? says.Name : null);
            Send("email", scopes.Contains("email") ? says.Email : null);
            Send("email_verified", scopes.Contains("email") ? says.Verified : null);
            if (person.TooMany && preset.IsEntra)
            {
                sent.Remove(claim);
                sent["_claim_names"] = new Dictionary<string, string> { [claim] = "src1" };
            }

            return JsonSerializer.SerializeToElement(sent);

            void Send(string name, object? value)
            {
                if (value is not null)
                {
                    sent[name] = value;
                }
            }
        }
    }

    [Fact]
    public async Task Whoever_the_directorys_groups_give_or_take_rights_is_noticed()
    {
        var seed = 21 + SeedFrom;
        var random = new Random(seed);
        // Somebody from the directory is an Admin, so keeping a group can be keeping that.
        await using var db = Open();
        db.Users.Add(new User { Username = "boss", GroupId = GroupLevels.Admin, Created = DateTime.UtcNow, AuthSource = DirectoryIdentity.Provider });
        await db.SaveChangesAsync(Ct);
        var all = DirectoryNames.Select(name => new LdapGroup($"cn={name},dc=example,dc=com", [name])).ToArray();
        var people = Enumerable.Range(0, 1 << all.Length).Select(set => all.Where((_, i) => (set & (1 << i)) != 0).ToArray()).ToArray();
        var (gives, takes, neither) = (0, 0, 0);
        for (var round = 0; round < 500 * Times; round++)
        {
            var before = Directory(random);
            var after = Directory(random, before);
            var (asks, taken) = (DirectoryGroupsAdmin.NeedsConfirmation(before, after), await DirectoryGroupsAdmin.TakesRightsAsync(db, before, after, Ct));
            _ = asks ? gives++ : taken ? takes++ : neither++;
            foreach (var direct in people)
            {
                foreach (var through in people.Where(through => direct.All(through.Contains)))
                {
                    foreach (var level in Accounts)
                    {
                        var (was, now) = (Gives(before), Gives(after));
                        string Say() => $"Seed {seed}, round {round}: [{string.Join(", ", through.Select(g => g.Dn))}] at {level} had {was}, gets {now}.\n{JsonSerializer.Serialize(before)}\n{JsonSerializer.Serialize(after)}";
                        Assert.True(asks || !(now <= GroupLevels.CoAdmin && now < was && now < level), Say());
                        // What the account has now and the old settings would have left it.
                        Assert.True(asks || taken || !((was <= GroupLevels.CoAdmin && now > was && now > level) || (now == int.MaxValue && was != now)), Say());

                        int Gives(DirectoryGroupSettings settings)
                        {
                            var decision = DirectoryGroupMapper.Decide(settings, new LdapGroups(settings.NestedGroups ? through : direct));
                            return !settings.Enabled ? level
                                : decision.Outcome == DirectoryGroupOutcome.Deny ? int.MaxValue
                                : Target(settings, decision) ?? level;
                        }
                    }
                }
            }
        }

        Assert.True(gives > 50 && takes > 50 && neither > 50, $"Seed {seed}: {gives} give, {takes} take, {neither} neither.");

        // As DirectoryGroupSync.TargetAsync, without asking the database a million times.
        static int? Target(DirectoryGroupSettings settings, DirectoryGroupDecision decision) => decision.Outcome switch
        {
            DirectoryGroupOutcome.Mapped => decision.GroupId != Missing ? decision.GroupId : settings.DefaultGroupId == Missing ? null : settings.DefaultGroupId,
            DirectoryGroupOutcome.Default => decision.GroupId == Missing ? null : decision.GroupId,
            _ => null,
        };
    }

    private static DirectoryGroupSettings Directory(Random random, DirectoryGroupSettings? from = null)
    {
        var next = JsonSerializer.Deserialize<DirectoryGroupSettings>(JsonSerializer.Serialize(from ?? new DirectoryGroupSettings { Enabled = true }))!;
        var changes = new Action[]
        {
            () => next.Mappings = Rows(),
            () => next.Mappings = Rows(),
            () => next.Mappings = Rows(),
            () => next.Enabled = random.Next(5) > 0,
            () => next.NestedGroups = random.Next(2) > 0,
            () => next.DefaultGroupId = random.Next(2) > 0 ? null : Levels[random.Next(4)],
            () => next.DenyWhenNoMatch = random.Next(3) == 0,
        };
        if (from is null)
        {
            Array.ForEach(changes, change => change());
        }
        else
        {
            changes[random.Next(changes.Length)]();
            // A save with a group that's gone is refused (ProblemAsync).
            next.Mappings = next.Mappings.Where(m => m.Value != Missing).ToDictionary();
            next.DefaultGroupId = next.DefaultGroupId == Missing ? null : next.DefaultGroupId;
        }

        return next;

        Dictionary<string, int> Rows()
        {
            var rows = next.Mappings.ToDictionary();
            var key = Pick(random, "Bosses", "cn=Bosses, dc=example, dc=com", "D\\Bosses", "Staff", "Friends", "friends ");
            if (!rows.Remove(key))
            {
                rows[key] = Levels[random.Next(4)];
            }

            return rows;
        }
    }

    private static T Pick<T>(Random random, params T[] from) => from[random.Next(from.Length)];
}
