namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>A HomePort account as the plan needs it. <paramref name="ShipIds"/>: who its sign-in links at SHIP's address of today are for.</summary>
internal sealed record ShipPlanAccount(
    int Id, string Username, string? PrincipalName, string? Email, int GroupId, bool Disabled, bool NameTrusted, bool HasOwnPassword, IReadOnlyList<Guid> ShipIds,
    IReadOnlyList<string> Tokens, bool IsLocal = false)
{
    /// <summary>
    /// The objectGUID a directory (LDAP) sign-in or an import stored. It counts when SHIP lists that person. Otherwise
    /// that directory may not be the one SHIP reads, and it only keeps the account from being matched by name.
    /// </summary>
    public Guid? DirectoryId { get; init; }

    /// <summary>
    /// People it was tied to at another address of SHIP. The objectGUID stays the same when only the address changes, so
    /// one that's in the feed counts. One that isn't still means the account belongs to somebody: its name matches nobody.
    /// </summary>
    public IReadOnlyList<Guid> OldShipIds { get; init; } = [];

    /// <summary>It's disabled because SHIP gave it no access, not by an Admin's hand. It comes back when SHIP does.</summary>
    public bool BlockedByShip { get; init; }

    /// <summary>Disabled while HomePort doesn't follow SHIP yet, whatever the reason. Then it only works again if an Admin says so.</summary>
    public bool AsksBack { get; init; }

    /// <summary>SHIP had added it, and nothing but "Put back as before" disabled it.</summary>
    public bool OnlyPutBack { get; init; }

    /// <summary>When somebody last signed in to it.</summary>
    public DateTime? LastSignIn { get; init; }

    /// <summary>HomePort followed SHIP before and nobody there was this account's, so somebody with its user name now is new.</summary>
    public bool WasUnmatched { get; init; }

    /// <summary>Locked in HomePort, so nobody signs in to it until an Admin ends that.</summary>
    public bool Locked { get; init; }

    /// <summary>Who HomePort followed them as, which is one of <see cref="OldShipIds"/> too.</summary>
    public Guid? FollowedAs { get; init; }
}

internal enum ShipOutcome
{
    /// <summary>HomePort can't tell who this is. Nothing happens until an Admin sorts it out.</summary>
    Conflict,

    /// <summary>A group is missing from SHIP's answer, so what they'd lose may be a mistake. They keep it.</summary>
    CantTell,
    LosesAccess,
    NotInLinkedGroup,
    LevelChange,
    NewAccount,

    /// <summary>SHIP is why the account is disabled, and now SHIP gives it access again.</summary>
    GetsAccessBack,

    /// <summary>An Admin disabled the account in HomePort before; SHIP doesn't turn it back on.</summary>
    StaysDisabled,
    NoChange,
}

/// <summary>What would happen to one person or account. Levels are HomePort group ids, null for no access.</summary>
internal sealed record ShipPlanRow(ShipOutcome Outcome, string Name, int? AccountId, Guid? ShipId, int? Before, int? After)
{
    /// <summary>Matched by the user name only, not by an earlier SHIP sign-in or the directory's id.</summary>
    public bool ByName { get; init; }

    /// <summary>
    /// Matched by name only, and an Admin has to say that it's the same person: an Admin or Co-Admin (before the mode
    /// starts), or an account that was blocked, which may be somebody else's from before.
    /// </summary>
    public bool NeedsTick => IsOldAccount || IsBlockedNow || (ByName && (Outcome != ShipOutcome.Conflict || NameTaken) && (Before ?? BlockedLevel) <= OwnWaters.Identity.GroupLevels.CoAdmin);

    /// <summary>
    /// An account that wasn't anybody's in SHIP before, and somebody there has its user name now. Whatever SHIP says about
    /// them, it isn't theirs and nobody gets in until an Admin ticks it.
    /// </summary>
    public bool IsOldAccount { get; init; }

    /// <summary>Blocked before HomePort follows SHIP, and SHIP gives them access. Without a tick it stays blocked.</summary>
    public bool IsBlockedNow { get; init; }

    /// <summary>One of <see cref="IsBlockedNow"/> that surely is this person's, and that only "Put back as before" blocked.</summary>
    public bool OnlyPutBack { get; init; }

    /// <summary>One that has to be ticked before the mode starts. The others are fine without: they just stay blocked.</summary>
    public bool MustTick => NeedsTick && !IsOldAccount && !IsBlockedNow;

    /// <summary>What HomePort knows about the account and SHIP about the person, so an Admin can tell whether they're the same.</summary>
    public string? Compare { get; init; }

    /// <summary>An Admin disabled the account by hand, and only its user name is the same. It stays disabled, and nobody gets it until an Admin ticks that it's theirs and enables it.</summary>
    public bool IsNobodys { get; init; }

    /// <summary>The level an account that gets its access back had before.</summary>
    public int? BlockedLevel { get; init; }

    /// <summary>Whether an account that works now would lose its access or a better level.</summary>
    public bool IsLoss => AccountId is not null && Before is not null && (After is null || After > Before);

    /// <summary>
    /// SHIP itself says they're disabled or deleted, which counts at once, also while the change to the account waits. No
    /// longer being shared with HomePort isn't that: one wrong choice in SHIP would shut everybody out.
    /// </summary>
    public bool IsShutByShip { get; init; }

    /// <summary>Whether HomePort knows that the account is this person's.</summary>
    public bool IsMatched => AccountId is not null && ShipId is not null && !Ambiguous && !IsNobodys && (Outcome != ShipOutcome.Conflict || NameTaken);

    /// <summary>They keep the old user name, because somebody else has the new one or it's too long. It never decides their level.</summary>
    public bool NameTaken { get; init; }

    /// <summary>Tied by id to more than one person or account, so nobody can say who it is. It never keeps access that none of them would have.</summary>
    public bool Ambiguous { get; init; }

    /// <summary>Whether an Admin has something to sort out before following could start.</summary>
    public bool NeedsSorting => Outcome == ShipOutcome.Conflict || ((NameTaken || Ambiguous) && After is not null);

    /// <summary>An Admin who can sign in with SHIP, once ticked if <see cref="NeedsTick"/>. One with something to sort out can't.</summary>
    public bool IsWorkingAdmin => IsAdmin && !Locked;

    /// <summary>The same, but maybe locked: then they can't sign in right now.</summary>
    public bool IsAdmin => After == OwnWaters.Identity.GroupLevels.Admin && ShipId is not null && !NeedsSorting;

    /// <summary>Locked in SHIP or in HomePort.</summary>
    public bool Locked { get; init; }

    public string? Detail { get; init; }

    /// <summary>The name SHIP shows for them.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Their user name in SHIP, which isn't always <see cref="Name"/>.</summary>
    public string? ShipName { get; init; }

    /// <summary>No email address, as with most service accounts and the built-in ones. Only a person can tell for sure.</summary>
    public bool MaybeNotAPerson { get; init; }
}

/// <summary>A linked level whose group, or a group inside it, isn't what HomePort expects. Nobody loses that level for it.</summary>
internal sealed record ShipLevelState(int GroupId, Guid ShipGroupId, string? Name, bool GroupMissing, IReadOnlyList<ShipNestedGroup> MissingInside, int People, IReadOnlyList<ShipNestedGroup> Nested)
{
    /// <summary>Whether people could seem to lose this level only because SHIP didn't list a group.</summary>
    public bool Frozen => GroupMissing || MissingInside.Count > 0;

    /// <summary>
    /// Who had the level through a missing group, so only they keep it. Null when that isn't known: then anybody could have.
    /// </summary>
    public IReadOnlySet<Guid>? HadItThroughMissing { get; init; }

    /// <summary>Whether somebody with one of these SHIP ids could seem to lose the level only because a group is missing. Without any id nobody can say.</summary>
    public bool FrozenFor(IReadOnlyCollection<Guid> ids) => Frozen && (HadItThroughMissing is null || ids.Count == 0 || ids.Any(HadItThroughMissing.Contains));

    /// <summary>How many active people SHIP lists in all.</summary>
    public int Everyone { get; init; }

    /// <summary>
    /// Whether the group holds everybody, or at least nine in ten: a primary group such as Domain Users does. Fine for
    /// Users, seldom meant for Admins. With one or two people it says nothing.
    /// </summary>
    public bool CoversEveryone => Everyone > 2 && People * 10 >= Everyone * 9;
}

/// <summary>The whole preview. Working it out reads nothing and changes nothing.</summary>
internal sealed record ShipPlan(IReadOnlyList<ShipPlanRow> Rows, IReadOnlyList<ShipLevelState> Levels, IReadOnlyList<(string Token, string Owner)> StoppedTokens, IReadOnlyList<string> PasswordUsers, bool HasAdmin)
{
    /// <summary>How many accounts know a SHIP id when none of those ids is in the answer: SHIP then reads another directory. Otherwise 0.</summary>
    public int UnknownIds { get; init; }

    public IEnumerable<ShipPlanRow> Of(ShipOutcome outcome) => Rows.Where(r => r.Outcome == outcome);
}
