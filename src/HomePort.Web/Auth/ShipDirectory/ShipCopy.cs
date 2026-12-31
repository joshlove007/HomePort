using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// HomePort's own copy of SHIP's people and groups. Only a complete, checked answer gets here, and storing it changes no
/// account. Runs in the caller's write transaction.
/// </summary>
internal static class ShipCopy
{
    /// <summary>How long somebody must be missing before a second full answer without them counts.</summary>
    public static readonly TimeSpan MissingFor = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The copy as the planner reads it. Someone SHIP removed is in it as <see cref="ShipPerson.Removed"/>, someone missing
    /// from two full answers isn't, and someone missing from only one is still as they were. A missing group isn't in it:
    /// the level links know it was there, and that freezes the level.
    /// </summary>
    public static async Task<ShipSnapshot> ReadAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var people = (await db.ShipPeople.AsNoTracking().Where(p => p.RemovedReason == null || p.RemovedReason != ShipReasons.Missing).ToListAsync(cancellationToken))
            .ToDictionary(p => p.Id, p => new ShipPerson(p.Id, p.Username, p.DisplayName, p.Email, p.Enabled && p.RemovedReason is null, p.Locked)
            {
                ChangedAt = p.ChangedAt,
                Removed = p.RemovedReason is not null,
            });
        var groups = await db.ShipGroups.AsNoTracking().Where(g => g.MissingSince == null).ToListAsync(cancellationToken);
        var members = (await db.ShipGroupMembers.AsNoTracking().ToListAsync(cancellationToken)).ToLookup(m => m.GroupId);
        var listed = groups.Select(g => g.Id).ToHashSet();
        return new ShipSnapshot(people, groups.ToDictionary(g => g.Id, g => new ShipGroup(g.Id, g.Name, g.Hidden,
            [.. members[g.Id].Where(m => !m.IsGroup && people.ContainsKey(m.MemberId)).Select(m => m.MemberId)],
            [.. members[g.Id].Where(m => m.IsGroup && listed.Contains(m.MemberId)).Select(m => m.MemberId)])))
        {
            HasTotals = true,
        };
    }

    /// <summary>Whether somebody was missing from the last full answer, so another full one has to say whether they're really gone.</summary>
    public static Task<bool> NeedsSnapshotAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.ShipPeople.AnyAsync(p => p.MissingSince != null && p.RemovedReason == null, cancellationToken);

    public static async Task StoreAsync(HomePortDb db, ShipSnapshot snapshot, DateTime now, CancellationToken cancellationToken)
    {
        var people = await db.ShipPeople.ToDictionaryAsync(p => p.Id, cancellationToken);
        var groups = await db.ShipGroups.ToDictionaryAsync(g => g.Id, cancellationToken);
        foreach (var person in snapshot.People.Values)
        {
            Save(db, people, person);
        }

        foreach (var gone in people.Values.Where(p => p.RemovedReason is null && !snapshot.People.ContainsKey(p.Id)))
        {
            // SHIP didn't say why, so once isn't enough.
            if (gone.MissingSince is not { } since)
            {
                gone.MissingSince = now;
            }
            else if (now - since >= MissingFor)
            {
                gone.RemovedReason = ShipReasons.Missing;
            }
        }

        foreach (var group in snapshot.Groups.Values)
        {
            Save(db, groups, group);
        }

        foreach (var gone in groups.Values.Where(g => !snapshot.Groups.ContainsKey(g.Id)))
        {
            gone.MissingSince ??= now;
        }

        await SaveMembersAsync(db, groups, [.. snapshot.Groups.Values], cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>False when the changes name somebody the copy doesn't have: then only a full answer will do, and nothing is saved.</summary>
    public static async Task<bool> StoreAsync(HomePortDb db, ShipChanges changes, DateTime now, CancellationToken cancellationToken)
    {
        if (changes.Items.Count == 0)
        {
            return true;
        }

        var people = await db.ShipPeople.ToDictionaryAsync(p => p.Id, cancellationToken);
        var groups = await db.ShipGroups.ToDictionaryAsync(g => g.Id, cancellationToken);
        var changed = changes.Items.Select(i => i.Group).OfType<ShipGroup>().ToList();
        var knownPeople = people.Keys.Concat(changes.Items.Where(i => i.Person is not null).Select(i => i.Id)).ToHashSet();
        var knownGroups = groups.Keys.Concat(changed.Select(g => g.Id)).ToHashSet();
        if (changed.Any(g => g.Members.Any(m => !knownPeople.Contains(m)) || g.MemberGroups.Any(m => !knownGroups.Contains(m))) ||
            knownPeople.Overlaps(knownGroups))
        {
            return false;
        }

        foreach (var item in changes.Items)
        {
            if (item.Person is { } person)
            {
                Save(db, people, person);
            }
            else if (item.Group is { } group)
            {
                Save(db, groups, group);
            }
            else if (item.IsGroup && groups.TryGetValue(item.Id, out var goneGroup))
            {
                goneGroup.MissingSince ??= now;
                goneGroup.RemovedReason = item.Removed;
            }
            else if (!item.IsGroup && people.TryGetValue(item.Id, out var gone))
            {
                gone.MissingSince ??= now;
                gone.RemovedReason = item.Removed;
            }
        }

        await SaveMembersAsync(db, groups, changed, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Brings the groups remembered inside each level's group up to date with the copy, so one that goes missing later
    /// still freezes the level. A group that's still listed but no longer inside was taken out on purpose. Returns whether
    /// anything changed. Then forgets missing groups that no level has to do with.
    /// </summary>
    public static async Task<bool> RememberNestedAsync(HomePortDb db, ShipDirectorySettings settings, ShipSnapshot copy, CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var link in settings.Links)
        {
            var (state, _) = ShipPlanner.Resolve(copy, link);
            if (state.GroupMissing)
            {
                continue;
            }

            List<ShipNestedGroup> nested = [.. state.Nested, .. state.MissingInside];
            nested.Sort((a, b) => a.Id.CompareTo(b.Id));
            if (state.Name != link.Name || !nested.Select(n => (n.Id, n.Name)).SequenceEqual(link.Nested.OrderBy(n => n.Id).Select(n => (n.Id, n.Name))))
            {
                (link.Name, link.Nested, changed) = (state.Name, nested, true);
            }
        }

        var needed = settings.Links.Select(l => l.ShipGroupId).Concat(settings.Links.SelectMany(l => l.Nested).Select(n => n.Id)).ToHashSet();
        var forget = (await db.ShipGroups.Where(g => g.MissingSince != null).ToListAsync(cancellationToken)).Where(g => !needed.Contains(g.Id)).ToList();
        if (forget.Count > 0)
        {
            var ids = forget.Select(g => g.Id).ToHashSet();
            db.ShipGroups.RemoveRange(forget);
            db.ShipGroupMembers.RemoveRange((await db.ShipGroupMembers.ToListAsync(cancellationToken)).Where(m => ids.Contains(m.GroupId) || ids.Contains(m.MemberId)));
            await db.SaveChangesAsync(cancellationToken);
        }

        return changed;
    }

    public static async Task ClearAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        await db.ShipGroupMembers.ExecuteDeleteAsync(cancellationToken);
        await db.ShipGroups.ExecuteDeleteAsync(cancellationToken);
        await db.ShipPeople.ExecuteDeleteAsync(cancellationToken);
    }

    private static void Save(HomePortDb db, Dictionary<Guid, ShipPersonRow> people, ShipPerson person)
    {
        if (!people.TryGetValue(person.Id, out var row))
        {
            people[person.Id] = row = new ShipPersonRow { Id = person.Id, Username = person.Username };
            db.ShipPeople.Add(row);
        }

        (row.Username, row.DisplayName, row.Email, row.Enabled, row.Locked, row.ChangedAt) =
            (person.Username, person.DisplayName, person.Email, person.Enabled, person.Locked, person.ChangedAt);
        (row.MissingSince, row.RemovedReason) = (null, null);
    }

    private static void Save(HomePortDb db, Dictionary<Guid, ShipGroupRow> groups, ShipGroup group)
    {
        if (!groups.TryGetValue(group.Id, out var row))
        {
            groups[group.Id] = row = new ShipGroupRow { Id = group.Id };
            db.ShipGroups.Add(row);
        }

        (row.Name, row.Hidden, row.MissingSince, row.RemovedReason) = (group.Name, group.Hidden, null, null);
    }

    // A group that's missing keeps its members, and stays inside its parent: SHIP leaves it out there as well.
    private static async Task SaveMembersAsync(HomePortDb db, Dictionary<Guid, ShipGroupRow> groups, List<ShipGroup> changed, CancellationToken cancellationToken)
    {
        var before = (await db.ShipGroupMembers.ToListAsync(cancellationToken)).ToLookup(m => m.GroupId);
        foreach (var group in changed)
        {
            var now = group.Members.Select(id => (Id: id, IsGroup: false)).Concat(group.MemberGroups.Select(id => (Id: id, IsGroup: true))).ToDictionary(m => m.Id, m => m.IsGroup);
            foreach (var member in before[group.Id])
            {
                if (now.Remove(member.MemberId, out var isGroup))
                {
                    member.IsGroup = isGroup;
                }
                else if (!member.IsGroup || groups.GetValueOrDefault(member.MemberId) is not { MissingSince: not null })
                {
                    db.ShipGroupMembers.Remove(member);
                }
            }

            db.ShipGroupMembers.AddRange(now.Select(m => new ShipGroupMember { GroupId = group.Id, MemberId = m.Key, IsGroup = m.Value }));
        }
    }
}
