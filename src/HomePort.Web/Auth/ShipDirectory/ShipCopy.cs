using System.Text.Json;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>What storing an answer has to write, worked out before the write lock is taken: only what's different.</summary>
internal sealed class ShipCopyChange
{
    public List<ShipPersonRow> NewPeople { get; } = [];

    public List<ShipPersonRow> ChangedPeople { get; } = [];

    public List<ShipGroupRow> NewGroups { get; } = [];

    public List<ShipGroupRow> ChangedGroups { get; } = [];

    public List<ShipGroupMember> NewMembers { get; } = [];

    public List<ShipGroupMember> GoneMembers { get; } = [];

    /// <summary>The groups as they are afterwards, without the people in them. Null when the answer was about no group.</summary>
    public ShipSnapshot? Groups { get; set; }

    public bool Any => NewPeople.Count + ChangedPeople.Count + NewGroups.Count + ChangedGroups.Count + NewMembers.Count + GoneMembers.Count > 0;
}

/// <summary>
/// HomePort's own copy of SHIP's people and groups. Only a complete, checked answer gets here, and storing it changes no
/// account. <see cref="ShipSync"/> is the only one that adds to it, one read at a time.
/// </summary>
internal static class ShipCopy
{
    /// <summary>How long somebody must be missing before a second full answer without them counts.</summary>
    public static readonly TimeSpan MissingFor = TimeSpan.FromMinutes(1);

    // Memberships written with one statement.
    private const int Batch = 20_000;

    /// <summary>
    /// The copy as the planner reads it. Someone SHIP removed is in it as <see cref="ShipPerson.Removed"/>, someone missing
    /// from two full answers isn't, and someone missing from only one is still as they were. A missing group is only in
    /// <see cref="ShipSnapshot.Missing"/>: the level links know it was there, and that freezes the level.
    /// </summary>
    public static async Task<ShipSnapshot> ReadAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var people = (await db.ShipPeople.AsNoTracking().Where(p => p.RemovedReason == null || p.RemovedReason != ShipReasons.Missing).ToListAsync(cancellationToken))
            .ToDictionary(p => p.Id, p => new ShipPerson(p.Id, p.Username, p.DisplayName, p.Email, p.Enabled && p.RemovedReason is null, p.Locked)
            {
                ChangedAt = p.ChangedAt,
                Removed = p.RemovedReason is not null,
                OutOfScope = p.RemovedReason == ShipReasons.OutOfScope,
            });
        var groups = await db.ShipGroups.AsNoTracking().ToListAsync(cancellationToken);
        return Snapshot(people, groups, await db.ShipGroupMembers.AsNoTracking().ToListAsync(cancellationToken));
    }

    private static ShipSnapshot Snapshot(Dictionary<Guid, ShipPerson> people, IReadOnlyCollection<ShipGroupRow> groups, IEnumerable<ShipGroupMember> memberships)
    {
        var members = memberships.ToLookup(m => m.GroupId);
        var missing = groups.Where(g => g.MissingSince is not null).ToDictionary(g => g.Id);
        var takenOut = TakenOut(missing, members);
        return new ShipSnapshot(people, groups.Where(g => g.MissingSince is null).ToDictionary(g => g.Id, g => new ShipGroup(g.Id, g.Name, g.Hidden,
            [.. members[g.Id].Where(m => !m.IsGroup && people.ContainsKey(m.MemberId)).Select(m => m.MemberId)],
            // One SHIP names but never listed stays, so it counts as missing here as well.
            [.. members[g.Id].Where(m => m.IsGroup && !missing.ContainsKey(m.MemberId)).Select(m => m.MemberId)])))
        {
            HasTotals = true,
            Missing = missing.Values.ToDictionary(g => g.Id, g => new ShipMissingGroup(
                new ShipGroup(g.Id, g.Name, g.Hidden, [.. members[g.Id].Where(m => !m.IsGroup).Select(m => m.MemberId)], [.. members[g.Id].Where(m => m.IsGroup).Select(m => m.MemberId)]),
                takenOut.Contains(g.Id))),
        };
    }

    // SHIP said these are gone, and no group they were in still has them: storing the parent's own word took them out. Only
    // a parent that was taken out itself doesn't matter.
    private static HashSet<Guid> TakenOut(Dictionary<Guid, ShipGroupRow> missing, ILookup<Guid, ShipGroupMember> members)
    {
        var takenOut = missing.Values.Where(g => WasRemoved(g)).Select(g => g.Id).ToHashSet();
        if (takenOut.Count == 0)
        {
            return takenOut;
        }

        // From every group that still counts, whatever it reaches still counts too.
        var open = new Stack<Guid>(members.Select(m => m.Key).Where(id => !takenOut.Contains(id)));
        while (open.TryPop(out var id))
        {
            foreach (var inside in members[id].Where(m => m.IsGroup && takenOut.Remove(m.MemberId)))
            {
                open.Push(inside.MemberId);
            }
        }

        return takenOut;
    }

    private static bool WasRemoved(ShipGroupRow group) => group is { MissingSince: not null, RemovedReason: ShipReasons.Deleted or ShipReasons.OutOfScope };

    /// <summary>Whether somebody was missing from the last full answer, so another full one has to say whether they're really gone.</summary>
    public static Task<bool> NeedsSnapshotAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.ShipPeople.AnyAsync(p => p.MissingSince != null && p.RemovedReason == null, cancellationToken);

    /// <summary>What a full answer changes.</summary>
    public static async Task<ShipCopyChange> CompareAsync(HomePortDb db, ShipSnapshot snapshot, DateTime now, CancellationToken cancellationToken)
    {
        var change = new ShipCopyChange();
        var people = await db.ShipPeople.AsNoTracking().ToDictionaryAsync(p => p.Id, cancellationToken);
        var groups = await db.ShipGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, cancellationToken);
        var members = await db.ShipGroupMembers.AsNoTracking().ToListAsync(cancellationToken);
        foreach (var person in snapshot.People.Values)
        {
            Compare(change, people.GetValueOrDefault(person.Id), person);
        }

        foreach (var gone in people.Values.Where(p => p.RemovedReason is null && !snapshot.People.ContainsKey(p.Id)))
        {
            // SHIP didn't say why, so once isn't enough.
            if (gone.MissingSince is not { } since)
            {
                gone.MissingSince = now;
                change.ChangedPeople.Add(gone);
            }
            else if (now - since >= MissingFor)
            {
                gone.RemovedReason = ShipReasons.Missing;
                change.ChangedPeople.Add(gone);
            }
        }

        foreach (var group in snapshot.Groups.Values)
        {
            Compare(change, groups, group);
        }

        foreach (var gone in groups.Values.Where(g => g.MissingSince is null && !snapshot.Groups.ContainsKey(g.Id)))
        {
            gone.MissingSince = now;
            change.ChangedGroups.Add(gone);
        }

        CompareMembers(change, groups, [.. snapshot.Groups.Values], members.ToLookup(m => m.GroupId));
        change.Groups = GroupsAfter(change, groups, members);
        return change;
    }

    /// <summary>
    /// What changes come to. Null when only a full answer will do: they name somebody the copy doesn't have, or take
    /// everybody out, which HomePort doesn't believe from a full answer either.
    /// </summary>
    public static async Task<ShipCopyChange?> CompareAsync(HomePortDb db, ShipChanges changes, DateTime now, CancellationToken cancellationToken)
    {
        var change = new ShipCopyChange();
        var changedGroups = changes.Items.Select(i => i.Group).OfType<ShipGroup>().ToList();
        var news = changes.Items.ToDictionary(i => i.Id);
        var ids = news.Keys.Concat(changedGroups.SelectMany(g => g.Members)).Distinct().ToList();
        var people = await db.ShipPeople.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        if (changedGroups.Any(g => g.Members.Any(m => !people.ContainsKey(m) && news.GetValueOrDefault(m)?.Person is null)) ||
            changes.Items.Any(i => (i.Group is not null || i.IsGroup) && people.ContainsKey(i.Id)))
        {
            return null;
        }

        var gone = changes.Items.Where(i => i is { Removed: not null, IsGroup: false }).Select(i => i.Id).ToList();
        if (gone.Count > 0 && changes.Items.All(i => i.Person is null) && !await db.ShipPeople.AnyAsync(p => p.RemovedReason == null && !gone.Contains(p.Id), cancellationToken))
        {
            return null;
        }

        var personIds = changes.Items.Where(i => i.Person is not null).Select(i => i.Id).ToList();
        if (await db.ShipGroups.AnyAsync(g => personIds.Contains(g.Id), cancellationToken))
        {
            return null;
        }

        foreach (var item in changes.Items)
        {
            if (item.Person is { } person)
            {
                Compare(change, people.GetValueOrDefault(person.Id), person);
            }
            else if (item is { IsGroup: false, Group: null } && people.TryGetValue(item.Id, out var row) && row.RemovedReason != item.Removed)
            {
                (row.MissingSince, row.RemovedReason) = (row.MissingSince ?? now, item.Removed);
                change.ChangedPeople.Add(row);
            }
        }

        if (changes.Items.All(i => i.Group is null && !i.IsGroup))
        {
            return change;
        }

        var groups = await db.ShipGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, cancellationToken);
        if (changedGroups.Any(g => g.MemberGroups.Any(m => !groups.ContainsKey(m) && news.GetValueOrDefault(m)?.Group is null)))
        {
            return null;
        }

        foreach (var item in changes.Items)
        {
            if (item.Group is { } group)
            {
                Compare(change, groups, group);
            }
            else if (item.IsGroup && groups.TryGetValue(item.Id, out var row) && row.RemovedReason != item.Removed)
            {
                (row.MissingSince, row.RemovedReason) = (row.MissingSince ?? now, item.Removed);
                change.ChangedGroups.Add(row);
            }
        }

        // The people in the groups SHIP named, and how all groups hang together.
        var named = changedGroups.Select(g => g.Id).ToList();
        var members = await db.ShipGroupMembers.AsNoTracking().Where(m => m.IsGroup || named.Contains(m.GroupId)).ToListAsync(cancellationToken);
        CompareMembers(change, groups, changedGroups, members.ToLookup(m => m.GroupId));
        change.Groups = GroupsAfter(change, groups, members);
        return change;
    }

    /// <summary>Writes it, in the caller's write transaction.</summary>
    public static async Task WriteAsync(HomePortDb db, ShipCopyChange change, CancellationToken cancellationToken)
    {
        db.ShipPeople.AddRange(change.NewPeople);
        db.ShipPeople.UpdateRange(change.ChangedPeople);
        db.ShipGroups.AddRange(change.NewGroups);
        db.ShipGroups.UpdateRange(change.ChangedGroups);
        await db.SaveChangesAsync(cancellationToken);
        // There can be hundreds of thousands of these, and everything else that writes is waiting.
        foreach (var some in change.GoneMembers.Chunk(Batch))
        {
            var rows = Json(some);
            await db.Database.ExecuteSqlAsync(
                $"""DELETE FROM "ShipGroupMembers" WHERE ("GroupId", "MemberId") IN (SELECT value ->> 0, value ->> 1 FROM json_each({rows}))""", cancellationToken);
        }

        foreach (var some in change.NewMembers.Chunk(Batch))
        {
            var rows = Json(some);
            await db.Database.ExecuteSqlAsync(
                $"""INSERT INTO "ShipGroupMembers" ("GroupId", "MemberId", "IsGroup") SELECT value ->> 0, value ->> 1, value ->> 2 FROM json_each({rows})""", cancellationToken);
        }
    }

    /// <summary>
    /// Brings the groups remembered inside each level's group up to date, so one that goes missing later still freezes the
    /// level. A group that was taken out on purpose isn't remembered. Returns whether <paramref name="settings"/> changed.
    /// </summary>
    public static bool RememberNested(ShipDirectorySettings settings, ShipSnapshot groups)
    {
        var changed = false;
        foreach (var link in settings.Links)
        {
            var (state, _) = ShipPlanner.Resolve(groups, link);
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

        return changed;
    }

    /// <summary>Forgets missing groups that no level has to do with.</summary>
    public static async Task ForgetGroupsAsync(HomePortDb db, ShipDirectorySettings settings, ShipSnapshot groups, CancellationToken cancellationToken)
    {
        var needed = settings.Links.Select(l => l.ShipGroupId).Concat(settings.Links.SelectMany(l => l.Nested).Select(n => n.Id)).ToHashSet();
        // What's inside one that's needed says who had the level through it.
        var open = new Stack<Guid>(needed);
        while (open.TryPop(out var id))
        {
            foreach (var inside in groups.Missing.GetValueOrDefault(id)?.Group.MemberGroups.Where(needed.Add) ?? [])
            {
                open.Push(inside);
            }
        }

        var forget = groups.Missing.Keys.Where(id => !needed.Contains(id)).ToList();
        if (forget.Count > 0)
        {
            await db.ShipGroupMembers.Where(m => forget.Contains(m.GroupId) || (m.IsGroup && forget.Contains(m.MemberId))).ExecuteDeleteAsync(cancellationToken);
            await db.ShipGroups.Where(g => forget.Contains(g.Id)).ExecuteDeleteAsync(cancellationToken);
        }
    }

    public static async Task ClearAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        await db.ShipGroupMembers.ExecuteDeleteAsync(cancellationToken);
        await db.ShipGroups.ExecuteDeleteAsync(cancellationToken);
        await db.ShipPeople.ExecuteDeleteAsync(cancellationToken);
    }

    private static void Compare(ShipCopyChange change, ShipPersonRow? row, ShipPerson person)
    {
        var isNew = row is null;
        row ??= new ShipPersonRow { Id = person.Id, Username = person.Username };
        var next = (person.Username, person.DisplayName, person.Email, person.Enabled, person.Locked, person.ChangedAt, (DateTime?)null, (string?)null);
        if (!isNew && next == (row.Username, row.DisplayName, row.Email, row.Enabled, row.Locked, row.ChangedAt, row.MissingSince, row.RemovedReason))
        {
            return;
        }

        (row.Username, row.DisplayName, row.Email, row.Enabled, row.Locked, row.ChangedAt, row.MissingSince, row.RemovedReason) = next;
        (isNew ? change.NewPeople : change.ChangedPeople).Add(row);
    }

    private static void Compare(ShipCopyChange change, Dictionary<Guid, ShipGroupRow> groups, ShipGroup group)
    {
        var next = (group.Name, group.Hidden, (DateTime?)null, (string?)null);
        if (!groups.TryGetValue(group.Id, out var row))
        {
            groups[group.Id] = row = new ShipGroupRow { Id = group.Id };
            change.NewGroups.Add(row);
        }
        else if (next == (row.Name, row.Hidden, row.MissingSince, row.RemovedReason))
        {
            return;
        }
        else
        {
            change.ChangedGroups.Add(row);
        }

        (row.Name, row.Hidden, row.MissingSince, row.RemovedReason) = next;
    }

    // A group that's just missing keeps its members, and stays inside its parent: SHIP leaves it out there as well. One
    // that SHIP said is gone leaves a parent that no longer names it.
    private static void CompareMembers(ShipCopyChange change, Dictionary<Guid, ShipGroupRow> groups, List<ShipGroup> changed, ILookup<Guid, ShipGroupMember> before)
    {
        foreach (var group in changed)
        {
            var now = group.Members.Select(id => (Id: id, IsGroup: false)).Concat(group.MemberGroups.Select(id => (Id: id, IsGroup: true))).ToDictionary(m => m.Id, m => m.IsGroup);
            foreach (var member in before[group.Id])
            {
                if (now.TryGetValue(member.MemberId, out var isGroup) && isGroup == member.IsGroup)
                {
                    now.Remove(member.MemberId);
                }
                else if (now.ContainsKey(member.MemberId) || !member.IsGroup || groups.GetValueOrDefault(member.MemberId) is not { MissingSince: not null } inside || WasRemoved(inside))
                {
                    change.GoneMembers.Add(member);
                }
            }

            change.NewMembers.AddRange(now.Select(m => new ShipGroupMember { GroupId = group.Id, MemberId = m.Key, IsGroup = m.Value }));
        }
    }

    private static ShipSnapshot GroupsAfter(ShipCopyChange change, Dictionary<Guid, ShipGroupRow> groups, List<ShipGroupMember> before)
    {
        var gone = change.GoneMembers.ToHashSet();
        return Snapshot([], groups.Values, before.Where(m => m.IsGroup && !gone.Contains(m)).Concat(change.NewMembers.Where(m => m.IsGroup)));
    }

    // The way the database writes a Guid.
    private static string Json(ShipGroupMember[] members) =>
        JsonSerializer.Serialize(members.Select(m => new object[] { Text(m.GroupId), Text(m.MemberId), m.IsGroup ? 1 : 0 }));

    private static string Text(Guid id) => id.ToString("D").ToUpperInvariant();
}
