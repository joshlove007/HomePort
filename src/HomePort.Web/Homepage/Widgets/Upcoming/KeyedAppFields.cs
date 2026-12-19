namespace HomePort.Web.Homepage.Widgets.Upcoming;

/// <summary>The editable copy of a <see cref="KeyedAppForm"/> the settings page binds to (MudBlazor needs setters).</summary>
internal sealed class KeyedAppFields
{
    public string? Url { get; set; }

    public string? Token { get; set; }

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public static KeyedAppFields From(KeyedAppForm form) => new()
    {
        Url = form.Url,
        Token = form.Token,
        DisableCertCheck = form.DisableCertCheck,
        UseCustomCertificate = form.UseCustomCertificate,
    };

    public KeyedAppForm ToForm() => new(Url, Token, DisableCertCheck, UseCustomCertificate);
}
