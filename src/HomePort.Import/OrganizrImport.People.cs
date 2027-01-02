using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// Groups, users and (only when asked for) sessions.
public sealed partial class OrganizrImport
{
    /// <summary><see cref="User.AuthSource"/> of imported accounts. Their <see cref="User.PasswordHash"/> may be an Organizr bcrypt hash (<see cref="IsBcryptHash"/>).</summary>
    public const string ImportedAuthSource = "import";

    /// <summary>
    /// <see cref="ExternalLogin.Provider"/> of the record saying where an imported user came from: issuer = the Organizr
    /// install's <c>uuid</c>, subject = the user's Organizr id. Not a sign-in method.
    /// </summary>
    public const string ImportProvenanceProvider = "organizr-import";

    /// <summary>
    /// Organizr's PHP <c>password_hash</c> output (<c>$2y$10$...</c>, 60 characters, data-model.md §4). HomePort's own
    /// hashes never start with <c>$</c>, so the hash itself says which way to verify it.
    /// </summary>
    public static bool IsBcryptHash(string? hash) =>
        hash is { Length: 60 } && hash[0] == '$' && hash[1] == '2' && hash[2] is 'a' or 'b' or 'x' or 'y' && hash[3] == '$';

    /// <summary>
    /// The <see cref="Session.Id"/> of an imported Organizr session: <see cref="ImportedSessionPrefix"/> and the
    /// Base64Url SHA-256 of its token. The token itself isn't stored; whoever checks an Organizr session cookie hashes it
    /// and looks the row up. The prefix (':' never occurs in HomePort's own session ids) marks the row as imported.
    /// </summary>
    public static string ImportedSessionId(string organizrToken) =>
        ImportedSessionPrefix + System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(organizrToken)));

    public const string ImportedSessionPrefix = "organizr:";

    private async Task ImportGroupsAsync(Run run, CancellationToken cancellationToken)
    {
        var count = run.Report.Count("Groups");
        run.Report.Mappings.Add(new("groups", "Groups (group_id kept as the id; HomePort's own keep their names)"));
        var groups = await db.Groups.ToDictionaryAsync(g => g.Id, cancellationToken);
        var importedDefaults = new List<Group>();
        var rows = run.Snapshot.Read("groups");
        // A group's id is its level, so it can't get another one: one made or renamed in HomePort keeps its name and image.
        // The groups every install starts with take Organizr's until someone changes them.
        var touched = await TouchedInHomePortAsync(run, ["group.create", "group.delete"], cancellationToken);
        var madeLevels = run.Made.Of(MadeGroups);
        foreach (var level in madeLevels.Keys.ToList())
        {
            if (touched.Contains(level) || !groups.TryGetValue(level, out var there) || !run.Made.GroupNames.TryGetValue(level, out var given) || !SameName(there.Name, given))
            {
                run.Made.ForgetGroup(level);
            }
        }

        var made = run.Made.Match(MadeGroups, rows, "group_id", groups, groups.GetValueOrDefault,
            (row, g) => !touched.Contains(g.Id) && NameIn(row, "group") is { } n && SameName(n, g.Name));
        var own = groups.Values.Where(g => !made.ContainsKey(g.Id) && !madeLevels.ContainsKey(g.Id) &&
            !OwnWatersIdentityModel.CreateDefaultGroups().Any(d => d.Id == g.Id && d.Name == g.Name && g.Image is null)).ToHashSet();
        count.Kept = own.Count;
        foreach (var group in own)
        {
            run.OwnGroups[group.Id] = (group.Name, null);
        }

        var ownDefault = groups.Values.FirstOrDefault(g => g.IsDefault && !OwnWatersIdentityModel.CreateDefaultGroups().Any(d => d.IsDefault && d.Id == g.Id) &&
            run.Made.Of(MadeDefaultGroup).GetValueOrDefault(0, -1) != g.Id);
        var keptNames = new List<string>();
        foreach (var row in rows)
        {
            count.Read++;
            var id = Int(row, "group_id");
            var name = Name(row.GetValueOrDefault("group"), 50, "Group", run.Report);
            if (id is not { } groupId || groupId is < 0 or > GroupLevels.Max || name is null)
            {
                count.Skipped++;
                run.Report.Warn($"Skipped a group without a usable name or level (row {Text(row, "id")}).");
                continue;
            }

            if (groups.TryGetValue(groupId, out var held) && own.Contains(held))
            {
                count.Skipped++;
                run.OwnGroups[groupId] = (held.Name, name);
                if (!SameName(held.Name, name))
                {
                    keptNames.Add($"'{held.Name}' (level {groupId.ToString(CultureInfo.InvariantCulture)}, '{name}' in Organizr)");
                }

                if (Flag(row, "default"))
                {
                    importedDefaults.Add(held);
                }

                continue;
            }

            var unique = UniqueName(name, 50, candidate => groups.Values.Any(g => g.Id != groupId && SameName(g.Name, candidate)));
            if (unique != name)
            {
                run.Report.Warn($"Group name '{name}' is already used by another group, so level {groupId} is named '{unique}'.");
                name = unique;
            }

            if (!groups.TryGetValue(groupId, out var group))
            {
                await ForgetDeletedGroupAsync(run, groupId, name, cancellationToken);
                group = new Group { Id = groupId, Name = name };
                db.Groups.Add(group);
                groups[groupId] = group;
                count.Created++;
            }
            else
            {
                count.Updated++;
            }

            madeLevels[groupId] = groupId;
            run.Made.GroupNames[groupId] = name;
            group.Name = name;
            group.Image = run.Images.Map(Text(row, "image"), $"group '{name}'");
            if (Flag(row, "default"))
            {
                importedDefaults.Add(group);
            }
        }

        // Exactly one default group (§D.10). Several: the least privileged one, the safest for new accounts.
        var chosen = importedDefaults.OrderByDescending(g => g.Id).FirstOrDefault();
        if (importedDefaults.Count > 1)
        {
            run.Report.Warn($"Organizr had {importedDefaults.Count} default groups; '{chosen!.Name}' is the default now.");
        }
        else if (chosen is null && count.Read > 0)
        {
            chosen = groups.Values.FirstOrDefault(g => g.IsDefault) ?? groups.GetValueOrDefault(GroupLevels.User);
            run.Report.Warn($"Organizr had no default group; new accounts get '{chosen?.Name}'.");
        }

        WarnList(run, "Groups set up in HomePort keep their name: ", keptNames, ". People and tabs Organizr has at that level belong to them now.");
        if (ownDefault is not null)
        {
            if (chosen is not null && chosen != ownDefault)
            {
                run.Report.Info($"New accounts still get the group '{ownDefault.Name}', as chosen in HomePort ('{chosen.Name}' in Organizr).");
            }

            chosen = ownDefault;
        }
        else if (chosen is not null)
        {
            run.Made.Of(MadeDefaultGroup)[0] = chosen.Id;
        }

        if (chosen is not null)
        {
            foreach (var group in groups.Values)
            {
                group.IsDefault = group == chosen;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // First in the report, so it's read before anyone confirms: this is about access, not names.
    private static void WarnJoining(Run run)
    {
        const int Shown = 10;
        foreach (var (level, names) in run.Joining.Reverse())
        {
            var (name, inOrganizr) = run.OwnGroups[level];
            var people = names.Count == 1 ? "1 person from Organizr gets" : $"{names.Count.ToString(CultureInfo.InvariantCulture)} people from Organizr get";
            var why = inOrganizr is null ? "their level in Organizr, where no group has it" : $"the level of their Organizr group '{inOrganizr}'";
            var more = names.Count > Shown ? $" and {(names.Count - Shown).ToString(CultureInfo.InvariantCulture)} more" : string.Empty;
            run.Report.Warnings.Insert(0, new(ImportSeverity.Warning,
                $"{people} HomePort's group '{name}' and can open everything that group can, because it has level {level.ToString(CultureInfo.InvariantCulture)}, {why}: " +
                $"{string.Join(", ", names.Take(Shown).Select(n => $"'{n}'"))}{more}.{(run.Report.Applied ? string.Empty : " If they shouldn't, move them to another group in Organizr before you import.")}"));
        }
    }

    /// <summary>
    /// Fills <see cref="ImportReport.Joining"/>, and stops an import the Admin didn't agree to: checked here, in the import
    /// itself, so people added in Organizr since the check count too.
    /// </summary>
    private async Task ReportJoiningAsync(Run run, bool apply, CancellationToken cancellationToken)
    {
        if (run.Joining.Count == 0)
        {
            return;
        }

        var apps = await db.GatedApps.AsNoTracking().OrderBy(a => a.Host).ThenBy(a => a.PathPrefix).ToListAsync(cancellationToken);
        var tabs = await db.Tabs.AsNoTracking().Where(t => t.Enabled).OrderBy(t => t.Order).ThenBy(t => t.Id).ToListAsync(cancellationToken);
        foreach (var (level, people) in run.Joining)
        {
            var (name, inOrganizr) = run.OwnGroups[level];
            run.Report.Joining.Add(new(level, name, inOrganizr, people,
                // As the gate decides (GateRules.IsAllowed), path rules included.
                [.. apps.Where(a => GroupLevels.Allows(level, a.MinGroupId) || a.AllowedGroupIds.Contains(level) ||
                    a.PathRules.Any(r => r.MinGroupId is { } min && GroupLevels.Allows(level, min))).Select(a => a.Host + a.PathPrefix)],
                // As the menu does (TabVisibility.IsVisible).
                [.. tabs.Where(t => (t.GroupIdMax <= level && level <= t.GroupId) || (t.AddToAdmin && level <= GroupLevels.CoAdmin)).Select(t => t.Name)]));
        }

        var named = run.Options.LetPeopleJoin;
        if (apply && run.Options.JoiningAgreed != run.Report.JoiningKey && !run.Report.Joining.TrueForAll(j => named.Any(n => SameName(n, j.Group))))
        {
            run.Report.Applied = false;
            throw new ImportException("People from Organizr would get into groups set up in HomePort, and nobody agreed to that yet, or it's different now than in the check. Nothing was written.") { Report = run.Report };
        }
    }

    // Apps may still allow a group that was deleted; one that comes in at its level isn't that group.
    private async Task ForgetDeletedGroupAsync(Run run, int groupId, string name, CancellationToken cancellationToken)
    {
        var apps = (await db.GatedApps.ToListAsync(cancellationToken)).Where(a => a.AllowedGroupIds.Contains(groupId)).ToList();
        if (apps.Count == 0)
        {
            return;
        }

        foreach (var app in apps)
        {
            app.AllowedGroupIds = [.. app.AllowedGroupIds.Where(id => id != groupId)];
        }

        run.Report.Warn($"Group '{name}' has the level of a deleted HomePort group that was allowed into {string.Join(", ", apps.Select(a => a.Host + a.PathPrefix))}. It isn't allowed in there; add it yourself if it should be.");
        var stamp = await db.Settings.FindAsync([GatedApp.ReloadSection], cancellationToken);
        if (stamp is null)
        {
            db.Settings.Add(stamp = new SettingsSection { Name = GatedApp.ReloadSection });
        }

        stamp.Json = new System.Text.Json.Nodes.JsonObject { ["value"] = Guid.NewGuid().ToString("N") }.ToJsonString();
        stamp.Updated = run.Now;
    }

    private async Task ImportUsersAsync(Run run, CancellationToken cancellationToken)
    {
        var count = run.Report.Count("Users");
        run.Report.Mappings.Add(new("users", "Users (ids kept unless HomePort has used them; bcrypt hashes, groups and avatars kept)"));
        var users = await db.Users.ToDictionaryAsync(u => u.Id, cancellationToken);
        // Keyed like the database compares names (NOCASE: ASCII letters only), so "Änne" and "änne" are two people.
        var idsByName = users.Values.ToDictionary(u => FoldAscii(u.Username), u => u.Id, StringComparer.Ordinal);
        // The same letters with an accent written another way (é as one character, or e and an accent) are the same name.
        var idsByKey = users.Values.OrderBy(u => u.Id).GroupBy(u => UserIdentifier.KeyOf(u.Username), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(u => u.Id).ToList(), StringComparer.Ordinal);
        int? WrittenAnotherWay(string username, int? ownId)
        {
            var key = UserIdentifier.KeyOf(username);
            // Someone who already has the name keeps it.
            return !idsByKey.TryGetValue(key, out var ids) || (ownId is { } own && ids.Contains(own))
                ? null
                : ids.Where(other => UserIdentifier.AsWritten(users[other].Username) != UserIdentifier.AsWritten(username)).Select(other => (int?)other).FirstOrDefault();
        }

        var groupIds = await db.Groups.Select(g => g.Id).ToHashSetAsync(cancellationToken);
        var defaultGroup = await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;
        var userSecrets = new List<(string Name, string Value)>();
        // Who an earlier import from this install brought over, by Organizr id. Usually the same id here, but not when a
        // HomePort account had it.
        var known = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.Provider == ImportProvenanceProvider && l.Issuer == run.SourceUuid)
            .ToDictionaryAsync(l => l.Subject, l => l.UserId, StringComparer.Ordinal, cancellationToken);
        var knownIds = known.Values.ToHashSet();
        count.Kept = users.Keys.Count(id => !knownIds.Contains(id) || id == run.Options.ActorUserId);
        // Every other account is someone else's and is never written to. Nor may an imported one take the names it signs
        // in with: an address two accounts share signs in neither.
        var keptIdentifiers = new Dictionary<string, int>(StringComparer.Ordinal);
        var keptAddresses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var identifier in await db.UserIdentifiers.AsNoTracking()
                     .Where(i => i.Kind != UserIdentifier.OtherEmailKind)
                     .OrderBy(i => i.UserId)
                     .ToListAsync(cancellationToken))
        {
            if (!knownIds.Contains(identifier.UserId) || identifier.UserId == run.Options.ActorUserId)
            {
                keptIdentifiers.TryAdd(identifier.Key, identifier.UserId);
                if (identifier.Kind != UserIdentifier.UsernameKind)
                {
                    keptAddresses.TryAdd(identifier.Key, identifier.UserId);
                }
            }
        }

        // People who land in a group HomePort's Admin set up for others, because it has the level of their Organizr group.
        var joining = run.Joining;
        var bcryptCount = 0;
        var lockScreenCount = 0;
        var rows = run.Snapshot.Read("users");
        // HomePort never uses an account's id twice, so nothing that still names a deleted one (an app's allow list, the
        // audit log) can come to mean someone else.
        var firstUnused = await FirstUnusedIdAsync("Users", users.Keys, cancellationToken);
        var nextId = await FirstUnusedIdAsync("Users", users.Keys.Concat(rows.Select(row => Int(row, "id") ?? 0)), cancellationToken);
        var ownTwoFactor = new HashSet<int>();

        foreach (var row in rows)
        {
            count.Read++;
            var id = Int(row, "id");
            // Organizr stores text HTML-escaped (O&#039;Connor); HomePort stores it as typed.
            var username = Decode(Text(row, "username"));
            if (id is not > 0 || username is null || username.Length > 100)
            {
                count.Skipped++;
                run.Report.Warn($"Skipped a user without a usable id or name (row {Text(row, "id")}).");
                continue;
            }

            // The same person as an earlier import from this install; only the provenance record decides that, not
            // anything they or an admin may have edited.
            var organizrId = id.Value.ToString(CultureInfo.InvariantCulture);
            var samePerson = known.TryGetValue(organizrId, out var userId);
            if (samePerson && userId == run.Options.ActorUserId)
            {
                // Never pull the account out from under whoever is running the import, mid-session.
                run.People[id.Value] = userId;
                count.Skipped++;
                run.Report.Info($"User '{username}' is the account running this import, so it stays as it is: name, email, group, password and two-factor sign-in.");
                continue;
            }

            if ((idsByName.TryGetValue(FoldAscii(username), out var otherId) || keptAddresses.TryGetValue(UserIdentifier.KeyOf(username), out otherId)) &&
                !(samePerson && otherId == userId))
            {
                count.Skipped++;
                run.Report.Warn($"Skipped user '{username}': HomePort account {otherId} already has that name, and stays as it is.");
                continue;
            }

            if (WrittenAnotherWay(username, samePerson ? userId : null) is { } holderId)
            {
                count.Skipped++;
                run.Report.Warn($"Skipped user '{username}': HomePort account {holderId} already has that name, and stays as it is.");
                continue;
            }

            if (!samePerson)
            {
                userId = id.Value;
                if (users.TryGetValue(userId, out var holder))
                {
                    userId = nextId++;
                    run.Report.Warn($"User '{username}' gets id {userId} instead of {organizrId}, because HomePort account '{holder.Username}' has that id. '{holder.Username}' stays as it is.");
                }
                else if (userId < firstUnused)
                {
                    userId = nextId++;
                    run.Report.Info($"User '{username}' gets id {userId} instead of {organizrId}, because a deleted HomePort account may have had that id.");
                }
            }

            var groupId = Int(row, "group_id");
            if (groupId is null || !groupIds.Contains(groupId.Value))
            {
                run.Report.Warn($"User '{username}' is in group {Text(row, "group_id") ?? "(none)"}, which doesn't exist; moved to the default group {defaultGroup}.");
                groupId = defaultGroup;
            }

            var hash = Text(row, "password");
            if (hash is not null && !IsBcryptHash(hash))
            {
                run.Report.Warn($"User '{username}' has a password hash in an unknown format; they need a password reset.");
                hash = null;
            }

            var authService = Text(row, "auth_service") ?? "internal";
            var totpSecret = authService.StartsWith("google::", StringComparison.Ordinal) && authService.Length > 8 ? authService[8..] : null;
            var (ownPassword, ownCode) = samePerson
                ? await KeptAdminSignInAsync(run, users[userId], hash, totpSecret, cancellationToken)
                : (false, false);
            bcryptCount += hash is not null && !ownPassword ? 1 : 0;

            // The same person keeps HomePort's own state: disabled, locked, how they sign in.
            if (!users.TryGetValue(userId, out var user))
            {
                user = new User { Id = userId, Username = username };
                db.Users.Add(user);
                users[userId] = user;
                count.Created++;
                // Results left by an account deleted before HomePort detached them on delete aren't this person's.
                await db.SpeedtestResults.Where(r => r.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, (int?)null), cancellationToken);
                await DetachPluginRowsAsync(userId, cancellationToken);
            }
            else
            {
                // Re-importing rewrites the account (password hash, name, email), so whatever was pending for it (a
                // two-factor challenge) ends; the same person's sessions are kept on purpose.
                user.RotateSecurityStamp();
                idsByName.Remove(FoldAscii(user.Username));
                idsByKey[UserIdentifier.KeyOf(user.Username)].Remove(userId);
                count.Updated++;
            }

            idsByName[FoldAscii(username)] = userId;
            if (!idsByKey.TryAdd(UserIdentifier.KeyOf(username), [userId]))
            {
                idsByKey[UserIdentifier.KeyOf(username)].Add(userId);
            }

            run.ImportedUserIds.Add(userId);
            // Also when Organizr's has the same name; not when they're in it already.
            if (run.OwnGroups.ContainsKey(groupId.Value) && Int(row, "group_id") == groupId && !(samePerson && user.GroupId == groupId))
            {
                if (!joining.TryGetValue(groupId.Value, out var names))
                {
                    joining[groupId.Value] = names = [];
                }

                names.Add(username);
            }

            run.People[id.Value] = userId;
            var email = Text(row, "email");
            if (email is not null && keptIdentifiers.TryGetValue(UserIdentifier.KeyOf(email), out var emailHolder))
            {
                run.Report.Warn($"User '{username}' is imported without an email address: HomePort account {emailHolder} already has it.");
                email = null;
            }

            user.Username = username;
            user.Email = email is { Length: <= 254 } && !User.IsReservedEmail(email) ? email : null;
            if (!ownPassword)
            {
                user.PasswordHash = hash;
                // Unknown: an Organizr hash of a directory account is its directory password (docs/spec/auth-and-sso.md §9 item 20).
                user.PasswordFromDirectory = null;
            }

            user.GroupId = groupId.Value;
            user.Image = run.Images.Map(Decode(Text(row, "image")), $"user '{username}'");
            user.Created = Loose.Time(row.GetValueOrDefault("register_date")) ?? run.Now;
            NoteForAlerts(run, user);
            // The import vouches for the username and email of an account it creates (single sign-on may link by them). The same person keeps whatever trust the account has now: removing their SSO
            // link cleared it, and a re-import mustn't let the next SSO sign-in link the account again by itself.
            if (!samePerson)
            {
                user.IdentifiersTrusted = true;
            }

            // Organizr's users.locked is its idle lock screen, not a block; HomePort's Locked is an admin's block. New
            // accounts start unblocked; the same person keeps whatever HomePort set.
            if (Flag(row, "locked"))
            {
                lockScreenCount++;
            }

            if (!samePerson)
            {
                user.Locked = false;
                user.AuthSource = ImportedAuthSource;
            }

            if (ownCode)
            {
                ownTwoFactor.Add(userId);
            }
            else if (totpSecret is not null)
            {
                userSecrets.Add(($"users.{userId}.totpSecret", totpSecret));
            }
            else if (authService != "internal" && !authService.StartsWith("oidc::", StringComparison.Ordinal))
            {
                run.Report.Warn($"User '{username}' has an unknown sign-in service setting; ignored.");
            }

            if (Text(row, "plex_token") is { } plexToken)
            {
                userSecrets.Add(($"users.{userId}.plexToken", plexToken));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (var (organizrId, userId) in run.People.Where(person => !knownIds.Contains(person.Value)))
        {
            db.ExternalLogins.Add(new ExternalLogin
            {
                Provider = ImportProvenanceProvider,
                Issuer = run.SourceUuid,
                Subject = organizrId.ToString(CultureInfo.InvariantCulture),
                UserId = userId,
                Linked = run.Now,
            });
        }

        await db.SaveChangesAsync(cancellationToken);

        WarnJoining(run);
        if (lockScreenCount > 0)
        {
            run.Report.Info($"{lockScreenCount} user(s) had Organizr's lock screen on (an idle tab). That isn't carried over: HomePort's lock is an admin's block, so they can sign in as usual.");
        }

        if (bcryptCount > 0)
        {
            run.Report.Info($"{bcryptCount} user(s) keep their Organizr password hash; it's checked and replaced by a HomePort hash at their next sign-in.");
        }

        var totpCount = userSecrets.Count(s => s.Name.EndsWith(".totpSecret", StringComparison.Ordinal));
        if (totpCount > 0)
        {
            run.Report.Info($"{totpCount} user(s) use two-factor sign-in; their TOTP secrets are stored encrypted and HomePort's sign-in asks for codes from the same authenticator app.");
        }

        foreach (var (name, value) in userSecrets)
        {
            await StoreSecretAsync(run, name, value, cancellationToken);
        }

        // A TOTP secret or Plex token the user no longer has in Organizr goes here too.
        foreach (var userId in run.ImportedUserIds)
        {
            foreach (var name in new[] { $"users.{userId}.totpSecret", $"users.{userId}.plexToken" })
            {
                if (!userSecrets.Exists(s => s.Name == name) && !(ownTwoFactor.Contains(userId) && name.EndsWith(".totpSecret", StringComparison.Ordinal)))
                {
                    await RemoveSecretAsync(run, name, cancellationToken);
                }
            }
        }
    }

    /// <summary>
    /// Whether an Admin or Co-Admin an earlier import made keeps the password and the two-factor sign-in they have in
    /// HomePort. A password still stored as Organizr's hash was never used or changed here, so it follows Organizr. Any
    /// other may have been changed here (a first sign-in replaces the hash too, so there's no telling), and so may a
    /// two-factor sign-in that differs: those stay.
    /// </summary>
    private async Task<(bool Password, bool TwoFactor)> KeptAdminSignInAsync(Run run, User user, string? hash, string? totpSecret, CancellationToken cancellationToken)
    {
        if (!GroupLevels.Allows(user.GroupId, GroupLevels.CoAdmin))
        {
            return (false, false);
        }

        var password = user.PasswordHash != hash && !IsBcryptHash(user.PasswordHash);
        var name = $"users.{user.Id.ToString(CultureInfo.InvariantCulture)}.totpSecret";
        var twoFactor = !run.Options.SkipSecrets &&
            (await secrets.ExistsAsync(name, cancellationToken) ? totpSecret is null || await secrets.GetAsync(name, cancellationToken) != totpSecret : totpSecret is not null);
        if (password || twoFactor)
        {
            var what = password && twoFactor ? "password and two-factor sign-in" : password ? "password" : "two-factor sign-in";
            run.Report.Warn($"{(user.GroupId == GroupLevels.Admin ? "Admin" : "Co-Admin")} '{user.Username}' keeps the {what} they have in HomePort, which may have changed since the last import. Organizr's isn't copied.");
        }

        return (password, twoFactor);
    }

    private async Task ImportSessionsAsync(Run run, CancellationToken cancellationToken)
    {
        var count = run.Report.Count("Sessions");
        var rows = run.Snapshot.Read("tokens");
        count.Read = rows.Count;
        var carried = new HashSet<string>(StringComparer.Ordinal);
        if (!run.Options.IncludeSessions)
        {
            count.Skipped = rows.Count;
            if (rows.Count > 0)
            {
                run.Report.Info("Organizr sessions aren't carried over, so everyone signs in once after the switch.");
            }

            await RemoveStaleImportedSessionsAsync(run, carried, cancellationToken);
            return;
        }

        run.Report.Mappings.Add(new("tokens", "Sessions (unexpired only, id = SHA-256 of the token, original expiry kept)"));
        run.Report.Warn("Organizr sessions are carried over. Don't do this if the old server may have been compromised: a copied session token stays valid until it expires.");
        var orphans = 0;
        var expired = 0;
        foreach (var row in rows)
        {
            var token = Text(row, "token");
            var userId = Int(row, "user_id");
            var expires = Loose.Time(row.GetValueOrDefault("expires"));
            // Only people this run matched: not skipped ones, not accounts that exist only in HomePort. The token itself
            // names the Organizr id, so it can't sign in someone who has another id here.
            if (token is null || userId is null || !run.People.TryGetValue(userId.Value, out var ownerId) || ownerId != userId)
            {
                orphans++;
                count.Skipped++;
                continue;
            }

            if (expires is null || expires <= run.Now)
            {
                expired++;
                count.Skipped++;
                continue;
            }

            var id = ImportedSessionId(token);
            carried.Add(id);
            var session = await db.Sessions.FindAsync([id], cancellationToken);
            if (session is null)
            {
                session = new Session { Id = id };
                db.Sessions.Add(session);
                count.Created++;
            }
            else
            {
                count.Updated++;
            }

            session.UserId = ownerId;
            session.Created = Loose.Time(row.GetValueOrDefault("created")) ?? run.Now;
            session.LastSeen = session.Created;
            session.Expires = expires.Value;
            session.IpAddress = Cut(Text(row, "ip"), 64);
            session.UserAgent = Cut(Text(row, "browser"), 500);
        }

        if (orphans > 0)
        {
            run.Report.Info($"{orphans} session(s) belong to users that weren't imported or have another id here, and were skipped.");
        }

        if (expired > 0)
        {
            run.Report.Info($"{expired} expired session(s) were skipped.");
        }

        await db.SaveChangesAsync(cancellationToken);
        await RemoveStaleImportedSessionsAsync(run, carried, cancellationToken);
    }

    /// <summary>
    /// Sessions an earlier import carried over for the users of this run that this run doesn't carry over (gone,
    /// expired or no longer opted into in Organizr's data) are removed. HomePort's own sessions are never touched, and
    /// neither are revoked imported ones: their row is what keeps the token signed out if a later import carries it over
    /// again (an import never un-revokes a session).
    /// </summary>
    private async Task RemoveStaleImportedSessionsAsync(Run run, HashSet<string> carried, CancellationToken cancellationToken)
    {
        var people = run.People.Values.ToList();
        var stale = (await db.Sessions
                .Where(s => s.Id.StartsWith(ImportedSessionPrefix) && !s.Revoked && people.Contains(s.UserId))
                .Select(s => s.Id)
                .ToListAsync(cancellationToken))
            .Where(id => !carried.Contains(id))
            .ToList();
        if (stale.Count == 0)
        {
            return;
        }

        await db.Sessions.Where(s => stale.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken);
        db.AccessChanged();
        run.Report.Info($"{stale.Count} session(s) carried over by an earlier import were ended: this import doesn't carry them over.");
    }

    private static string? Decode(string? text) => text is null ? null : System.Net.WebUtility.HtmlDecode(text).Trim() is { Length: > 0 } decoded ? decoded : null;

    /// <summary>
    /// Refuses an import after which nobody could administer HomePort, or the Admin running it couldn't sign in again:
    /// at least one enabled, unlocked user in the Admin group must be able to sign in by the rules sign-in itself applies
    /// (see <see cref="CanSignIn"/>). A dry run reports it instead, so the admin sees it before applying.
    /// </summary>
    private async Task CheckAnAdminRemainsAsync(Run run, bool apply, HashSet<int> before, CancellationToken cancellationToken)
    {
        await KeepLocalAdminsAsync(run, before, cancellationToken);
        var directory = await ReadDirectoryAsync(cancellationToken);
        await ReportLostPasswordsAsync(run, directory, cancellationToken);
        var after = await AdminsWhoCanSignInAsync(run, directory, cancellationToken);
        string message;
        if (run.Options.ActorUserId is { } actor && before.Contains(actor) && !after.Contains(actor))
        {
            message = "After this import you couldn't sign in with your own account any more: it signs in through a directory or single sign-on that Organizr's settings change. Choose Make local for it on the Users page, or import as another Admin.";
        }
        else if (after.Count == 0)
        {
            var how = directory.Mode == "external"
                ? "Passwords are checked by the directory only, but an Admin with a local account and a password in HomePort is enough: run 'admin create-admin <user>' and then 'admin make-local <user>' (for an existing Admin, Make local on the Users page does the same), and import again. A link to a single sign-on provider that works in HomePort now is enough too."
                : "An admin needs a password HomePort can check (the command 'admin create-admin <user>' makes one with it), or a link to a single sign-on provider that works in HomePort now.";
            message = $"After this import no account in the Admin group could sign in (enabled, unlocked, and able to sign in), so nobody could administer HomePort. {how} A directory whose settings the import changes doesn't count, since nobody has signed in through it yet.";
        }
        else
        {
            return;
        }

        if (apply)
        {
            throw new ImportException(message);
        }

        run.Report.Warn("Applying would fail: " + message);
    }

    /// <summary>
    /// Organizr's settings can switch sign-in to the directory only, which refuses HomePort passwords. HomePort's own
    /// Admins, who signed in with one until now (<paramref name="before"/>), become local-only accounts then, as with
    /// Make local on the Users page, so the import doesn't lock them out.
    /// </summary>
    private async Task KeepLocalAdminsAsync(Run run, HashSet<int> before, CancellationToken cancellationToken)
    {
        var directory = await ReadDirectoryAsync(cancellationToken);
        if (directory.Mode != "external")
        {
            return;
        }

        var after = await AdminsWhoCanSignInAsync(run, directory, cancellationToken);
        var lockedOut = before.Where(id => !after.Contains(id) && !run.ImportedUserIds.Contains(id)).ToList();
        foreach (var admin in await db.Users.Where(u => lockedOut.Contains(u.Id)).OrderBy(u => u.Id).ToListAsync(cancellationToken))
        {
            // A directory account's saved password is a copy of its directory password, not one of its own.
            if (admin.PasswordHash is null || admin.PasswordFromDirectory == true || admin.AuthSource == DirectoryIdentity.Provider)
            {
                run.Report.Warn($"Admin '{admin.Username}' can't sign in after this import: sign-in uses the directory only, and the account isn't linked to it.");
                continue;
            }

            db.ExternalLogins.RemoveRange(await db.ExternalLogins.Where(l => l.UserId == admin.Id && l.Provider == DirectoryIdentity.Provider).ToListAsync(cancellationToken));
            admin.AuthSource = "local";
            admin.DirectorySignInDisabled = true;
            admin.DirectoryObjectId = null;
            admin.IdentifiersTrusted = false;
            run.Report.Info($"Sign-in uses the directory only after this import. HomePort's own Admin '{admin.Username}' becomes a local account, so its HomePort password keeps working.");
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // Everyone else whose HomePort password stops working, for the report: Admins are dealt with one by one above.
    private async Task ReportLostPasswordsAsync(Run run, ImportedDirectory directory, CancellationToken cancellationToken)
    {
        if (directory.Mode != "external")
        {
            return;
        }

        var issuer = directory.Issuer;
        var names = (await db.Users.AsNoTracking()
                .Where(u => u.GroupId != GroupLevels.Admin && u.PasswordHash != null && !u.DirectorySignInDisabled && !u.Disabled &&
                    !db.ExternalLogins.Any(l => l.UserId == u.Id && l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer))
                .OrderBy(u => u.Id)
                .Select(u => new { u.Id, u.Username })
                .ToListAsync(cancellationToken))
            // HomePort's own lose theirs when the mode changes; imported ones when HomePort's own directory was kept.
            .Where(u => run.ImportedUserIds.Contains(u.Id) ? run.KeptOtherDirectory : run.ModeBefore != "external")
            .Select(u => $"'{u.Username}'")
            .ToList();
        if (names.Count == 0)
        {
            return;
        }

        const int Shown = 10;
        var who = names.Count == 1 ? "1 other HomePort account can't sign in with its" : $"{names.Count.ToString(CultureInfo.InvariantCulture)} other HomePort accounts can't sign in with their";
        var more = names.Count > Shown ? $" and {(names.Count - Shown).ToString(CultureInfo.InvariantCulture)} more" : string.Empty;
        run.Report.Warn($"{who} HomePort password after this import, because sign-in uses the directory only: {string.Join(", ", names.Take(Shown))}{more}. " +
            "Link them to the directory, or choose Make local for them, on the Users page.");
    }

    // The security alerts go by what the audit log says about an account: a new address, another password, and joining or leaving the Admins or Co-Admins.
    private void NoteForAlerts(Run run, User user)
    {
        var entry = db.Entry(user);
        if (entry.State is EntityState.Added or EntityState.Detached)
        {
            return;
        }

        var from = entry.Property(u => u.GroupId).OriginalValue;
        List<string> changed = [];
        if (AdminEmailChanges.IsOther(entry.Property(u => u.Email).OriginalValue, user.Email))
        {
            changed.Add("email");
        }

        // Not one that was only taken away: nobody can sign in with that.
        if (user.PasswordHash is not null && user.PasswordHash != entry.Property(u => u.PasswordHash).OriginalValue)
        {
            changed.Add("password");
        }

        if (from != user.GroupId && (from <= GroupLevels.CoAdmin || user.GroupId <= GroupLevels.CoAdmin))
        {
            changed.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"group {from} to {user.GroupId}"));
        }

        if (changed.Count > 0)
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = run.Now, UserId = run.Options.ActorUserId, Username = run.Options.ActorUsername, Action = "user.update",
                Detail = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"User {user.Id} '{user.Username}': {string.Join(", ", changed)}, from Organizr"),
            });
        }
    }

    /// <summary>The enabled, unlocked accounts in the Admin group that can sign in while <paramref name="directory"/> is the directory in use.</summary>
    private async Task<HashSet<int>> AdminsWhoCanSignInAsync(Run run, ImportedDirectory directory, CancellationToken cancellationToken)
    {
        var admins = await db.Users.AsNoTracking().Where(u => u.GroupId == GroupLevels.Admin && !u.Disabled && !u.Locked).ToListAsync(cancellationToken);
        var adminIds = admins.Select(u => u.Id).ToList();
        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => adminIds.Contains(l.UserId) && l.Provider != ImportProvenanceProvider)
            .Select(l => new { l.UserId, l.Provider, l.Issuer, l.Subject })
            .ToListAsync(cancellationToken);
        var sso = await ReadSsoAsync(cancellationToken);
        var withSso = links.Where(l => l.Provider != DirectoryIdentity.Provider && SsoLinkWorks(sso, run.SsoBefore, l.Provider)).Select(l => l.UserId).ToHashSet();
        var issuer = directory.Issuer;
        var directoryChanged = await DirectoryChangedAsync(run, cancellationToken);
        var directoryLinks = links.Where(l => !directoryChanged && l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer).Select(l => (l.UserId, l.Subject)).ToHashSet();
        return [.. admins.Where(admin => CanSignIn(admin, directory, withSso, directoryLinks)).Select(admin => admin.Id)];
    }

    private static string? Cut(string? text, int maxLength) => text is null || text.Length <= maxLength ? text : text[..maxLength];
}
