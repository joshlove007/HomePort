using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Oidc;

/// <summary>
/// What a save is said to give or take, against what sign-in's own code then does with the same people: made-up settings,
/// one or two of them changed, and somebody in every kind of group and account.
/// </summary>
public sealed class RightsComparisonTests : IDisposable
{
    private const int Missing = 77;

    private static readonly int[] Levels = [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User, Missing];

    private static readonly string[] DirectoryNames = ["Bosses", "Staff", "Friends"];

    private static readonly int[] Accounts = [GroupLevels.Admin, GroupLevels.CoAdmin, GroupLevels.User];

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    private sealed record Person(string Account, int Level, string[] Groups, string[] Unsigned, string[] Roles, bool Verified)
    {
        public override string ToString() => $"{Account} at {Level} in [{string.Join(", ", Groups)}], unsigned [{string.Join(", ", Unsigned)}], roles [{string.Join(", ", Roles)}]{(Verified ? ", verified" : "")}";
    }

    [Theory]
    [InlineData("generic", 11)]
    [InlineData("keycloak", 12)]
    [InlineData("ship", 13)]
    public async Task Whoever_single_sign_on_gives_admin_rights_is_asked_about(string providerId, int seed)
    {
        var random = new Random(seed);
        var preset = OidcPresets.Find(providerId)!;
        await _test.AddUserAsync("keeper", GroupLevels.Admin);
        var groups = await _test.WithDbAsync(db => db.Groups.AsNoTracking().ToListAsync(Ct));
        var (gave, silent) = (0, 0);
        for (var round = 0; round < 100; round++)
        {
            var before = Settings(random);
            var after = Settings(random, before);
            if (OidcAdminRights.Question(Config(before), Config(after), groups) is not null)
            {
                gave++;
                continue;
            }

            silent++;
            foreach (var person in People(random))
            {
                var now = await SignInAsync(preset, after, person);
                if (now is not { } level || level > GroupLevels.CoAdmin)
                {
                    continue;
                }

                var was = await SignInAsync(preset, before, person);
                // Somebody who keeps the rights the account has isn't given any.
                Assert.False(was is null || (level < was && (person.Account == "none" || level < person.Level)),
                    $"Round {round}: {person} gets {level}, had {(was is null ? "no way in" : $"{was}")}.\n{Text(before)}\n{Text(after)}");
            }
        }

        Assert.True(gave > 10 && silent > 10, $"{gave} asked, {silent} not.");

        static string Text((OidcSettings Shared, OidcProviderSettings Provider) s) => JsonSerializer.Serialize(s.Shared) + JsonSerializer.Serialize(s.Provider);

        OidcConfig Config((OidcSettings Shared, OidcProviderSettings Provider) s) => new(s.Shared, new Dictionary<string, OidcProviderSettings> { [providerId] = s.Provider });
    }

    private static (OidcSettings Shared, OidcProviderSettings Provider) Settings(Random random, (OidcSettings Shared, OidcProviderSettings Provider)? from = null)
    {
        var shared = JsonSerializer.Deserialize<OidcSettings>(JsonSerializer.Serialize(from?.Shared ?? new OidcSettings { Enabled = true }))!;
        var provider = JsonSerializer.Deserialize<OidcProviderSettings>(JsonSerializer.Serialize(from?.Provider ?? new OidcProviderSettings
        {
            Enabled = true, ClientId = "homeport", DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration",
        }))!;
        var changes = new Action[]
        {
            () => shared.Enabled = from is null || random.Next(4) > 0,
            () => provider.Enabled = from is null || random.Next(4) > 0,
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
            () => provider.Scopes = random.Next(3) == 0 ? ["openid", "profile"] : ["openid", "profile", "groups"],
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
                    var key = Pick(random, "owners", "OWNERS", "/guests/owners", "D\\owners", "owners@example.com", "staff", "friends");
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
                for (var i = 0; i < 3; i++)
                {
                    yield return new(account, level, In(random, i), random.Next(3) == 0 ? In(random, 2) : [], random.Next(2) == 0 ? In(random, 1) : [], random.Next(2) == 0);
                }
            }
        }

        static string[] In(Random random, int most) => [.. Enumerable.Range(0, most).Select(_ => Pick(random, "owners", "/guests/owners", "D\\owners", "D\\owners@example.com", "staff", "friends")).Distinct()];
    }

    /// <summary>The level somebody's next sign-in leaves them at, or null when it's refused. Nothing stays behind.</summary>
    private Task<int?> SignInAsync(OidcPreset preset, (OidcSettings Shared, OidcProviderSettings Provider) settings, Person person) => _test.WithDbAsync(async db =>
    {
        var (shared, provider) = settings;
        if (!shared.Enabled || !provider.Enabled)
        {
            return null;
        }

        const string Issuer = "https://id.example.com";
        var claims = new Dictionary<string, object> { ["iss"] = Issuer, ["sub"] = "s1", ["preferred_username"] = "pat", ["email"] = "pat@example.com", ["roles"] = person.Roles };
        // As RedeemAsync puts them together: what isn't signed fills in unless keys are pinned. SHIP sends groups when asked.
        if (preset.Id != OidcPresets.Ship || preset.ScopesFor(provider).Contains("groups"))
        {
            claims["groups"] = provider.PinnedKeys.Count == 0 && person.Groups.Length == 0 ? person.Unsigned : person.Groups;
        }

        if (person.Verified)
        {
            claims["email_verified"] = true;
        }

        var identity = OidcIdentity.From(JsonSerializer.SerializeToElement(claims), preset.GroupClaimFor(provider, shared), preset, provider);
        var mapped = GroupMapper.Map(identity.Groups, provider.GroupMappings is { Count: > 0 } own ? own : shared.GroupMappings ?? [], shared.GroupMappingMode);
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
                db.ExternalLogins.Add(new ExternalLogin { Provider = preset.Id, Issuer = Issuer, Subject = "s1", User = user, Linked = DateTime.UtcNow });
            }

            await db.SaveChangesAsync(Ct);
        }

        try
        {
            var updates = provider.ShouldUpdateGroups(shared);
            return await OidcAccounts.FindOrLinkAsync(db, shared, preset.Id, "the provider", identity, mapped, updates, provider.LinkAdmins, DateTime.UtcNow, NullLogger.Instance, Ct) is { } found
                ? await OidcAccounts.GroupAfterMappingAsync(db, shared, found, mapped, updates, Ct)
                : (await OidcAccounts.NewAccountAsync(db, shared, "the provider", identity, mapped, DateTime.UtcNow, Ct)).GroupId;
        }
        catch (OidcSignInException)
        {
            return (int?)null;
        }
        finally
        {
            db.ChangeTracker.Clear();
            await db.ExternalLogins.ExecuteDeleteAsync(Ct);
            await db.Users.Where(u => u.Username != "keeper").ExecuteDeleteAsync(Ct);
        }
    });

    [Fact]
    public async Task Whoever_the_directorys_groups_give_or_take_rights_is_noticed()
    {
        var random = new Random(21);
        // Somebody from the directory is an Admin, so keeping a group can be keeping that.
        await _test.AddUserAsync("boss", GroupLevels.Admin, change: u => u.AuthSource = DirectoryIdentity.Provider);
        var all = DirectoryNames.Select(name => new LdapGroup($"cn={name},dc=example,dc=com", [name])).ToArray();
        var people = Enumerable.Range(0, 1 << all.Length).Select(set => all.Where((_, i) => (set & (1 << i)) != 0).ToArray()).ToArray();
        await _test.WithDbAsync(async db =>
        {
            var (gives, takes, neither) = (0, 0, 0);
            for (var round = 0; round < 1500; round++)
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
                            string Say() => $"Round {round}: [{string.Join(", ", through.Select(g => g.Dn))}] at {level} had {was}, gets {now}.\n{JsonSerializer.Serialize(before)}\n{JsonSerializer.Serialize(after)}";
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

            Assert.True(gives > 50 && takes > 50 && neither > 50, $"{gives} give, {takes} take, {neither} neither.");
            return true;

            // As DirectoryGroupSync.TargetAsync, without asking the database a million times.
            static int? Target(DirectoryGroupSettings settings, DirectoryGroupDecision decision) => decision.Outcome switch
            {
                DirectoryGroupOutcome.Mapped => decision.GroupId != Missing ? decision.GroupId : settings.DefaultGroupId == Missing ? null : settings.DefaultGroupId,
                DirectoryGroupOutcome.Default => decision.GroupId == Missing ? null : decision.GroupId,
                _ => null,
            };
        });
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

    private static string Pick(Random random, params string[] from) => from[random.Next(from.Length)];
}
