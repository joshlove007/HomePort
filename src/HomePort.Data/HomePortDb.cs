using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HomePort.Data;

/// <summary>
/// The HomePort database. Endpoints and pages use it directly (no repository layer). All times are UTC.
/// Schema changes go through the coordinator, see docs/development.md.
/// </summary>
public sealed class HomePortDb(DbContextOptions<HomePortDb> options) : DbContext(options), IIdentityDb
{
    public DbSet<User> Users => Set<User>();

    public DbSet<Group> Groups => Set<Group>();

    public DbSet<Category> Categories => Set<Category>();

    public DbSet<Tab> Tabs => Set<Tab>();

    public DbSet<HomepageItem> HomepageItems => Set<HomepageItem>();

    public DbSet<BookmarkCategory> BookmarkCategories => Set<BookmarkCategory>();

    public DbSet<Bookmark> Bookmarks => Set<Bookmark>();

    public DbSet<SettingsSection> Settings => Set<SettingsSection>();

    public DbSet<Secret> Secrets => Set<Secret>();

    public DbSet<Session> Sessions => Set<Session>();

    public DbSet<ExternalLogin> ExternalLogins => Set<ExternalLogin>();

    public DbSet<AuditEntry> AuditLog => Set<AuditEntry>();

    public DbSet<SpeedtestResult> SpeedtestResults => Set<SpeedtestResult>();

    public DbSet<GatedApp> GatedApps => Set<GatedApp>();

    public DbSet<GateHandshakeCode> GateHandshakeCodes => Set<GateHandshakeCode>();

    public DbSet<AccountToken> AccountTokens => Set<AccountToken>();

    public DbSet<Invite> Invites => Set<Invite>();

    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    public DbSet<HealthCheckResult> HealthCheckResults => Set<HealthCheckResult>();

    public DbSet<SecurityAlertDelivery> SecurityAlertDeliveries => Set<SecurityAlertDelivery>();

    public DbSet<KnownDevice> KnownDevices => Set<KnownDevice>();

    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();

    public DbSet<Announcement> Announcements => Set<Announcement>();

    public DbSet<AnnouncementDismissal> AnnouncementDismissals => Set<AnnouncementDismissal>();

    public DbSet<IdempotencyKey> IdempotencyKeys => Set<IdempotencyKey>();

    public DbSet<AgentPlan> AgentPlans => Set<AgentPlan>();

    public DbSet<UserIdentifier> UserIdentifiers => Set<UserIdentifier>();

    public DbSet<LogbookSource> LogbookSources => Set<LogbookSource>();

    public DbSet<LogbookKey> LogbookKeys => Set<LogbookKey>();

    public DbSet<SyncSkip> SyncSkips => Set<SyncSkip>();

    public DbSet<LogbookEntry> LogbookEntries => Set<LogbookEntry>();

    public DbSet<LogbookHeartbeat> LogbookHeartbeats => Set<LogbookHeartbeat>();

    public DbSet<ShipPersonRow> ShipPeople => Set<ShipPersonRow>();

    public DbSet<ShipGroupRow> ShipGroups => Set<ShipGroupRow>();

    public DbSet<ShipGroupMember> ShipGroupMembers => Set<ShipGroupMember>();

    public DbSet<ShipAccount> ShipAccounts => Set<ShipAccount>();

    /// <summary>What waits for the current save or transaction (<see cref="AccessChanged"/>, <see cref="OnCommit"/>).</summary>
    public AccessChangeHooks AccessHooks { get; } = new();

    /// <summary>Who changes accounts with this context, for the entry about an Admin's new email address (<see cref="AdminEmailChanges"/>).</summary>
    public AdminEmailChanges.Actor? AccountsChangedBy { get; set; }

    /// <summary>How many old addresses got no message about such a change, because too many were waiting to be sent.</summary>
    public int AddressesNotTold { get; internal set; }

    // The library keeps every account's identifier rows in step with it, in one transaction with the save, which a new
    // email address always is.
    public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
        OwnWatersIdentityDb.SaveChanges(this, acceptAllChangesOnSuccess, accept =>
        {
            var found = AdminEmailChanges.Add(this);
            try
            {
                var saved = base.SaveChanges(accept);
                found?.Saved();
                return saved;
            }
            catch
            {
                found?.Forget();
                throw;
            }
        });

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) =>
        OwnWatersIdentityDb.SaveChangesAsync(this, acceptAllChangesOnSuccess, async (accept, token) =>
        {
            var found = AdminEmailChanges.Add(this);
            try
            {
                var saved = await base.SaveChangesAsync(accept, token);
                found?.Saved();
                return saved;
            }
            catch
            {
                found?.Forget();
                throw;
            }
        }, cancellationToken);

    /// <summary>
    /// Runs <paramref name="action"/> once the current transaction commits, never when it's rolled back or abandoned: for
    /// what mustn't happen over a change that didn't, such as an email about it.
    /// </summary>
    public void OnCommit(Action action) => AccessHooks.OnCommit(this, action);

    /// <summary>
    /// Call after changing users or sessions with <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> in a way that can end or
    /// narrow access (revoking sessions, for example), so caches of access decisions drop what they read. Tracked changes
    /// through <c>SaveChanges</c> are noticed on their own. See <see cref="AccessGeneration"/>.
    /// </summary>
    public void AccessChanged() => AccessHooks.AccessChanged(this);

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.AddInterceptors(AccessGeneration.Interceptor);

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.ApplyOwnWatersConventions();

    /// <summary>
    /// <c>Owner</c> (stored as <c>homeport</c>, <c>rigging</c>, <c>ship</c> or <c>external</c>, <c>homeport</c> by default) and
    /// <c>OwnerRef</c> of a tab, category or gated app, indexed together so an owner's items are found by its own ids.
    /// </summary>
    private static void OwnedBy<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> entity)
        where T : class
    {
        entity.Property<ItemOwner>(nameof(Tab.Owner))
            .HasConversion(new ValueConverter<ItemOwner, string>(
                v => v == ItemOwner.Rigging ? "rigging" : v == ItemOwner.External ? "external" : v == ItemOwner.Ship ? "ship" : "homeport",
                v => v == "rigging" ? ItemOwner.Rigging : v == "external" ? ItemOwner.External : v == "ship" ? ItemOwner.Ship : ItemOwner.HomePort))
            .HasMaxLength(10)
            .HasDefaultValue(ItemOwner.HomePort);
        entity.HasIndex(nameof(Tab.Owner), nameof(Tab.OwnerRef));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Users, groups, sessions, external logins, account tokens, invites, known devices and user identifiers.
        modelBuilder.ApplyOwnWatersIdentity();

        // NOCASE makes SQLite compare (and enforce uniqueness) without regard to ASCII case, like Organizr.
        modelBuilder.Entity<Category>(category =>
        {
            category.HasIndex(c => c.CategoryId).IsUnique();
            category.Property(c => c.Name).UseCollation("NOCASE");
            category.HasIndex(c => c.Name).IsUnique();
            OwnedBy(category);
        });

        modelBuilder.Entity<Tab>(tab =>
        {
            tab.Property(t => t.Name).UseCollation("NOCASE");
            tab.HasIndex(t => t.Name).IsUnique();
            OwnedBy(tab);
        });

        modelBuilder.Entity<BookmarkCategory>(category =>
        {
            category.HasIndex(c => c.CategoryId).IsUnique();
            category.Property(c => c.Name).UseCollation("NOCASE");
            category.HasIndex(c => c.Name).IsUnique();
        });

        modelBuilder.Entity<AuditEntry>(audit =>
        {
            audit.HasIndex(a => a.Time);
            // The audit page filters by user or action, newest first. The recorded name compares without regard to
            // ASCII case, like Users.Username, so that filter can use its index too.
            audit.HasIndex(a => new { a.UserId, a.Time });
            audit.Property(a => a.Username).UseCollation("NOCASE");
            audit.HasIndex(a => new { a.Username, a.Time });
            audit.HasIndex(a => new { a.Action, a.Time });
        });

        modelBuilder.Entity<SpeedtestResult>().HasIndex(r => r.UserId);

        modelBuilder.Entity<GatedApp>(app =>
        {
            // A host is one app; path-mode apps all sit on HomePort's host, one per prefix.
            app.HasIndex(a => a.Host).IsUnique().HasFilter("\"PathPrefix\" IS NULL");
            app.HasIndex(a => a.PathPrefix).IsUnique().HasFilter("\"PathPrefix\" IS NOT NULL");
            app.HasIndex(a => a.TabId);
            OwnedBy(app);
            app.Property(a => a.Mode).HasConversion<string>().HasMaxLength(10);
            app.ComplexCollection(a => a.PathRules, rules =>
            {
                rules.ToJson();
                rules.Property(r => r.Access).HasConversion<string>();
            });
            app.ComplexCollection(a => a.HeaderRules, rules =>
            {
                rules.ToJson();
                rules.Property(r => r.Direction).HasConversion<string>();
                rules.Property(r => r.Action).HasConversion<string>();
            });
        });

        modelBuilder.Entity<GateHandshakeCode>().HasIndex(c => c.Expires);

        modelBuilder.Entity<ChatMessage>(message =>
        {
            message.HasIndex(m => m.Time);
            message.HasIndex(m => m.UserId);
        });

        modelBuilder.Entity<HealthCheckResult>().HasIndex(r => new { r.Uuid, r.Time });

        modelBuilder.Entity<SecurityAlertDelivery>().HasIndex(d => d.Time);
        modelBuilder.Entity<SecurityAlertDelivery>().HasIndex(d => d.AlertId);

        modelBuilder.Entity<ApiToken>(token =>
        {
            token.HasIndex(t => t.TokenHash).IsUnique();
            token.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            token.Property(t => t.Kind).HasDefaultValue(ApiToken.KindScript);
        });

        modelBuilder.Entity<IdempotencyKey>(key =>
        {
            key.HasIndex(k => new { k.Caller, k.Key }).IsUnique();
            key.HasIndex(k => k.Expires);
        });

        modelBuilder.Entity<AgentPlan>(plan =>
        {
            plan.HasIndex(p => new { p.Status, p.Expires });
            plan.HasIndex(p => p.CreatedByTokenId);
            plan.HasIndex(p => new { p.CreatedByTokenId, p.ClientRef }).IsUnique().HasFilter("\"ClientRef\" IS NOT NULL");
            plan.HasIndex(p => p.SharedOwner);
            plan.HasIndex(p => new { p.SharedOwner, p.ClientRef }).IsUnique().HasFilter("\"SharedOwner\" IS NOT NULL AND \"ClientRef\" IS NOT NULL");
        });

        modelBuilder.Entity<Announcement>(announcement =>
        {
            announcement.Property(a => a.Severity).HasConversion<string>().HasMaxLength(10);
            announcement.HasIndex(a => a.Ends);
        });

        modelBuilder.Entity<AnnouncementDismissal>(dismissal =>
        {
            dismissal.HasKey(d => new { d.AnnouncementId, d.UserId });
            dismissal.HasIndex(d => d.UserId);
            dismissal.HasOne<Announcement>().WithMany().HasForeignKey(d => d.AnnouncementId).OnDelete(DeleteBehavior.Cascade);
            dismissal.HasOne<User>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LogbookSource>(source =>
        {
            source.Property(s => s.State).HasConversion<string>().HasMaxLength(10);
            source.HasIndex(s => s.TokenId).IsUnique();
            source.HasIndex(s => s.Source);
            source.HasOne(s => s.Token).WithMany().HasForeignKey(s => s.TokenId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<SyncSkip>().HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<LogbookEntry>(entry =>
        {
            entry.HasIndex(e => new { e.Source, e.EventId }).IsUnique();
            entry.HasIndex(e => new { e.Source, e.Time });
            entry.HasIndex(e => e.Received);
            entry.Property(e => e.Notify).HasConversion<string>().HasMaxLength(10);
            entry.HasIndex(e => e.Notify);
            entry.HasIndex(e => e.CountedIn);
        });

        modelBuilder.Entity<LogbookHeartbeat>().HasIndex(h => new { h.Source, h.EventId }).IsUnique();

        MapShipDirectory(modelBuilder);
    }

    /// <summary>What following SHIP keeps (<see cref="ShipPersonRow"/> and the rest). On its own, apart from how the accounts are mapped.</summary>
    private static void MapShipDirectory(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ShipPersonRow>(person =>
        {
            person.Property(p => p.Enabled).HasDefaultValue(false);
            person.Property(p => p.Locked).HasDefaultValue(false);
        });
        modelBuilder.Entity<ShipGroupRow>().Property(g => g.Hidden).HasDefaultValue(false);
        modelBuilder.Entity<ShipGroupMember>(member =>
        {
            member.HasKey(m => new { m.GroupId, m.MemberId });
            member.Property(m => m.IsGroup).HasDefaultValue(false);
        });
        modelBuilder.Entity<ShipAccount>(account =>
        {
            // Unique when set (SQLite allows any number of NULLs in a unique index).
            account.HasIndex(a => a.ShipId).IsUnique();
            account.Property(a => a.Added).HasDefaultValue(false);
            account.HasOne<User>().WithOne().HasForeignKey<ShipAccount>(a => a.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
