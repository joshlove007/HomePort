namespace HomePort.Web.Admin.Audit;

/// <summary>The <c>audit</c> settings section. Only admins change it.</summary>
internal sealed class AuditSettings
{
    public const string Section = "audit";

    public const int MaxRetentionDays = 36500;

    /// <summary>Entries older than this are deleted once a day. 0 keeps them forever.</summary>
    public int RetentionDays { get; set; } = 365;
}
