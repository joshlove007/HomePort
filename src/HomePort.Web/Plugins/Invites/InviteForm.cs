namespace HomePort.Web.Plugins.Invites;

/// <summary>
/// The admin page's "New invite" form. An invite for an email address works once, so while an address is filled in
/// the number of accounts reads 1 (what will be made); clearing the address brings back the number chosen before.
/// </summary>
internal sealed class InviteForm
{
    private string? _email;
    private int _uses = 1;
    private int _usesWithoutEmail = 1;

    public string? Name { get; set; }

    public string? Email
    {
        get => _email;
        set
        {
            var had = HasEmail;
            _email = value;
            if (HasEmail && !had)
            {
                _usesWithoutEmail = _uses;
                _uses = 1;
            }
            else if (!HasEmail && had)
            {
                _uses = _usesWithoutEmail;
            }
        }
    }

    public bool HasEmail => !string.IsNullOrWhiteSpace(_email);

    public int GroupId { get; set; }

    public int Days { get; set; }

    /// <summary>Accounts the invite can make: always 1 while there's an address.</summary>
    public int Uses
    {
        get => _uses;
        set => _uses = HasEmail ? 1 : value;
    }

    public bool SendEmail { get; set; }
}
