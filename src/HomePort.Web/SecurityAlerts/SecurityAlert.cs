namespace HomePort.Web.SecurityAlerts;

/// <summary>The kinds of event that alert the admins, each with its own switch on the Security alerts page.</summary>
internal enum SecurityEvent
{
    NewAdmin,
    FailedSignIns,
    NewDevice,
    ProtectionOff,
    ImportRun,
    BackupRestore,
    AgentPlan,
    AppPublic,
    CredentialDue,

    /// <summary>A Logbook source of this kind reported an alert (Logbook.LogbookNotifier).</summary>
    RiggingAlert,
    ShipAlert,

    /// <summary>A trusted API token changed its own items without approval.</summary>
    TrustedChange,

    /// <summary>A certificate of HomePort's own was added or renewed.</summary>
    Certificate,
    Test,
}

/// <summary>
/// One alert, as every channel sends it. Built only from account names, addresses, counts and HomePort's own words,
/// never from a value that could be a secret (passwords, tokens, keys, audit details that might hold one).
/// </summary>
/// <param name="ThrottleKey">One alert per key per <see cref="SecurityAlertThrottle.Window"/>: the event and its account or address.</param>
internal sealed record SecurityAlert(
    SecurityEvent Event,
    string Title,
    string Text,
    DateTime Time,
    string ThrottleKey,
    string? Account = null,
    string? Address = null)
{
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>How many events this alert stands for: more than one for a summary of alerts held back.</summary>
    public int Count { get; init; } = 1;

    /// <summary>About an Admin or Co-Admin account: never capped or merged with others, and queued with the urgent ones.</summary>
    public bool Privileged { get; init; }

    /// <summary>
    /// Raised whatever its event's switch says, like the warning that alerts were switched off, and queued in places of its
    /// own (<see cref="SecurityAlertSender.OwnCapacity"/>).
    /// </summary>
    public bool Always { get; init; }

    /// <summary>The accounts (names, redacted) or addresses it's about, for summaries that merge several.</summary>
    public IReadOnlyList<string> Subjects { get; init; } = [];

    /// <summary>Who did it, for the summary of those held back. Null: <see cref="Account"/>, if anybody. Empty: nobody it knows, or <see cref="How"/> says it.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? By { get; init; }

    /// <summary>The summary of those held back names their <see cref="Subjects"/> even if the first alert had the same.</summary>
    public bool NameAgain { get; init; }

    /// <summary>
    /// What kinds of change it's about, for one key that covers several: one of a kind that hasn't alerted in the window yet
    /// goes out at once, as does one that made something weaker (<see cref="Weakened"/>), as far as <see cref="SecurityAlertThrottle.OrdinaryPlaces"/> go. Empty: only the first of its key does.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary>
    /// The fields that got weaker, among its <see cref="Subjects"/>. One that's weaker than what alerted last in the window goes
    /// out at once like a new kind, and the summary names them first.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Settings.WeakerField> Weakened { get; init; } = [];

    /// <summary>The changed fields with a number, stricter ones too: the next one is compared with what this alert said.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Settings.WeakerField> Numbers { get; init; } = [];

    /// <summary>
    /// The changed fields that decide who signs in, with their marks. The throttle compares them with what they were at the last alert,
    /// whoever changed them (<see cref="SecurityAlertThrottle.TryPass"/>).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Settings.WeakerField> WhoSignsIn { get; init; } = [];

    /// <summary>What says who somebody is at sign-in after the change (<see cref="Settings.TokenFields.Parts"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> InUse { get; init; } = [];

    /// <summary>Which way it came, such as "by an import from Organizr", for the summary of those held back: they have it in common.</summary>
    public string? How { get; init; }

    public static string Key(SecurityEvent kind) => kind switch
    {
        SecurityEvent.NewAdmin => "new-admin",
        SecurityEvent.FailedSignIns => "failed-signins",
        SecurityEvent.NewDevice => "new-device",
        SecurityEvent.ProtectionOff => "protection-off",
        SecurityEvent.ImportRun => "import",
        SecurityEvent.BackupRestore => "restore",
        SecurityEvent.AgentPlan => "agent-plan",
        SecurityEvent.AppPublic => "app-public",
        SecurityEvent.CredentialDue => "credential-due",
        SecurityEvent.RiggingAlert => "rigging-alert",
        SecurityEvent.ShipAlert => "ship-alert",
        SecurityEvent.TrustedChange => "trusted-change",
        SecurityEvent.Certificate => "certificate",
        _ => "test",
    };

    public static string Words(SecurityEvent kind) => kind switch
    {
        SecurityEvent.NewAdmin => "New admin",
        SecurityEvent.FailedSignIns => "Failed sign-ins",
        SecurityEvent.NewDevice => "New device",
        SecurityEvent.ProtectionOff => "Protection turned off",
        SecurityEvent.ImportRun => "Import",
        SecurityEvent.BackupRestore => "Restore",
        SecurityEvent.AgentPlan => "Agent plan",
        SecurityEvent.AppPublic => "App made public",
        SecurityEvent.CredentialDue => "Credential due",
        SecurityEvent.RiggingAlert => "Rigging alert",
        SecurityEvent.ShipAlert => "SHIP alert",
        SecurityEvent.TrustedChange => "Change without approval",
        SecurityEvent.Certificate => "Certificate",
        _ => "Test",
    };
}
