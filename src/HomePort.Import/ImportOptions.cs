namespace HomePort.Import;

public sealed class ImportOptions
{
    /// <summary>
    /// Carry over Organizr's unexpired sessions. Off by default: everyone signs in once after the switch
    /// (docs/spec/auth-and-sso.md §9 item 8).
    /// </summary>
    public bool IncludeSessions { get; init; }

    /// <summary>Don't store any secret from config.php; the admin enters them again in HomePort.</summary>
    public bool SkipSecrets { get; init; }

    /// <summary>
    /// Organizr's web root, to copy uploaded tab images (<c>data/userTabs</c>) and avatars
    /// (<c>plugins/images/userAvatars</c>). When null it's worked out from where config.php sits
    /// (<c>&lt;web root&gt;/data/config/config.php</c> or <c>api/config/config.php</c>).
    /// </summary>
    public string? WebRoot { get; init; }

    /// <summary>Image files handed over separately (the wizard's upload), matched to references by file name.</summary>
    public IReadOnlyList<string> ImageFiles { get; init; } = [];

    /// <summary>
    /// <see cref="ImportReport.JoiningKey"/> of the check whose <see cref="ImportReport.Joining"/> the Admin agreed to. An import
    /// that would do anything else there stops.
    /// </summary>
    public string? JoiningAgreed { get; init; }

    /// <summary>HomePort groups Organizr's people may get into, by name: the command line's way to agree.</summary>
    public IReadOnlyCollection<string> LetPeopleJoin { get; init; } = [];

    /// <summary>Who runs the import, for the audit log. Their own account is never rewritten.</summary>
    public int? ActorUserId { get; init; }

    public string? ActorUsername { get; init; }
}
