using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// The Invites and Chat plugins' tables (docs/spec/data-model.md, "Other tables").
public sealed partial class OrganizrImport
{
    /// <summary>
    /// Organizr's <c>invites</c> rows become <see cref="Invite"/>s, matched again on re-import by their code's hash (the
    /// code itself isn't stored). Organizr's invites don't expire; unused ones stay usable once, in the default group.
    /// </summary>
    private async Task ImportInvitesAsync(Run run, CancellationToken cancellationToken)
    {
        var rows = run.Snapshot.Read("invites");
        if (rows.Count == 0)
        {
            return;
        }

        var count = run.Report.Count("Invites");
        count.Read = rows.Count;
        run.Report.Mappings.Add(new("invites", "Invites (codes kept only as a hash)"));
        var defaultGroup = await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken);
        var groupId = defaultGroup is > GroupLevels.CoAdmin and not (GroupLevels.AnySignedIn or GroupLevels.Guest) ? defaultGroup.Value : GroupLevels.User;
        var invites = await db.Invites.ToDictionaryAsync(i => i.CodeHash, StringComparer.Ordinal, cancellationToken);
        var usable = 0;
        foreach (var row in rows)
        {
            var code = Text(row, "code");
            if (code is null || Invite.Normalize(code).Length is < 4 or > 64)
            {
                count.Skipped++;
                continue;
            }

            var hash = Invite.HashOf(code);
            var valid = string.Equals(Text(row, "valid"), "Yes", StringComparison.OrdinalIgnoreCase);
            if (!invites.TryGetValue(hash, out var invite))
            {
                invite = new Invite { CodeHash = hash, GroupId = groupId, MaxUses = 1, Created = Loose.Time(row.GetValueOrDefault("date")) ?? run.Now };
                db.Invites.Add(invite);
                invites[hash] = invite;
                count.Created++;
            }
            else if (invite.CreatedByUserId is not null)
            {
                // Someone made an invite with the same code in HomePort.
                count.Kept++;
                count.Skipped++;
                continue;
            }
            else
            {
                count.Updated++;
            }

            // A use in HomePort since the last import counts too.
            invite.UseCount = Math.Max(invite.UseCount, valid ? 0 : invite.MaxUses);
            usable += invite.IsUsedUp ? 0 : 1;
            invite.Name = Cut(Decode(Text(row, "username")), 100);
            var email = Text(row, "email");
            invite.Email = email is { Length: <= 254 } && email.Contains('@', StringComparison.Ordinal) ? email : null;
            invite.CreatedByName = Cut(Decode(Text(row, "invitedby")), 100);
            // A use in HomePort since the last import stays, unless Organizr has a newer one.
            var usedThere = Loose.Time(row.GetValueOrDefault("dateused"));
            if (invite.LastUsed is null || usedThere > invite.LastUsed)
            {
                invite.LastUsed = usedThere;
                invite.LastUsedBy = Cut(Decode(Text(row, "usedby")), 100);
            }
            invite.Type = Cut(Text(row, "type")?.ToLowerInvariant(), 20) ?? "plex";
        }

        if (usable > 0)
        {
            run.Report.Info($"{usable} unused invite(s) were imported. In HomePort an invite creates a HomePort account in the default group; it doesn't share Plex or Emby libraries.");
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Organizr's <c>chatroom</c> rows become <see cref="ChatMessage"/>s with their ids. A message belongs to an account
    /// only when its user name is one this import brought over; the sender's address is never kept.
    /// </summary>
    private async Task ImportChatAsync(Run run, CancellationToken cancellationToken)
    {
        var rows = run.Snapshot.Read("chatroom");
        if (rows.Count == 0)
        {
            return;
        }

        var count = run.Report.Count("Chat messages");
        count.Read = rows.Count;
        run.Report.Mappings.Add(new("chatroom", "Chat messages (addresses dropped)"));
        var people = run.People.Values.ToList();
        var imported = await db.Users.Where(u => people.Contains(u.Id)).Select(u => new { u.Id, u.Username }).ToListAsync(cancellationToken);
        var byName = imported.GroupBy(u => FoldAscii(u.Username)).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        // The same message is recognised by what it says, not only its id: someone may have chatted in HomePort already.
        var existing = await db.ChatMessages.AsNoTracking().ToDictionaryAsync(m => m.Id, cancellationToken);
        var known = existing.Values.Select(m => (m.Time, m.Username, m.Text)).ToHashSet();
        var firstUnused = await FirstUnusedIdAsync("ChatMessages", [], cancellationToken);
        var nextId = await FirstUnusedIdAsync("ChatMessages", rows.Select(row => Int(row, "id") ?? 0), cancellationToken);
        var matched = 0;
        foreach (var row in rows)
        {
            var id = Int(row, "id");
            var text = Decode(Text(row, "message"));
            if (id is not > 0 || text is null)
            {
                count.Skipped++;
                continue;
            }

            var name = Cut(Decode(Text(row, "username")), 100) ?? "Unknown";
            text = Cut(text, 2000)!;
            var time = Loose.Time(row.GetValueOrDefault("date"));
            if ((existing.TryGetValue(id.Value, out var there) && there.Username == name && there.Text == text) || (time is { } at && known.Contains((at, name, text))))
            {
                matched++;
                count.Updated++;
                continue;
            }

            db.ChatMessages.Add(new ChatMessage
            {
                Id = id.Value < firstUnused ? nextId++ : id.Value,
                Time = time ?? run.Now,
                UserId = byName.TryGetValue(FoldAscii(name), out var userId) ? userId : null,
                Username = name,
                Text = text,
            });
            count.Created++;
        }

        count.Kept = existing.Count - Math.Min(matched, existing.Count);

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Chat messages and invites left by a deleted account stay, but don't become those of a new account with its id.</summary>
    private async Task DetachPluginRowsAsync(int userId, CancellationToken cancellationToken)
    {
        await db.ChatMessages.Where(m => m.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(m => m.UserId, (int?)null), cancellationToken);
        await db.Invites.Where(i => i.CreatedByUserId == userId).ExecuteUpdateAsync(s => s.SetProperty(i => i.CreatedByUserId, (int?)null), cancellationToken);
    }
}
