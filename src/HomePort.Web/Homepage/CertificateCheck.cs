namespace HomePort.Web.Homepage;

/// <summary>
/// How strictly a widget's HTTPS certificate is checked, from its two switches (as <c>IntegrationHttp.TlsFor</c>
/// applies them: skipping wins over the custom CA). The settings pages keep a stored password only when a change
/// doesn't weaken the check.
/// </summary>
internal static class CertificateCheck
{
    /// <summary>
    /// True when going from the <paramref name="before"/> switches to the <paramref name="after"/> ones checks the
    /// certificate less strictly: no check is weaker than the uploaded CA (which doesn't check the host name), which is
    /// weaker than the normal check. Turning the CA on after no check at all tightens it.
    /// </summary>
    public static bool Weakens((bool DisableCertCheck, bool UseCustomCertificate) before, (bool DisableCertCheck, bool UseCustomCertificate) after) =>
        Strength(after) < Strength(before);

    private static int Strength((bool DisableCertCheck, bool UseCustomCertificate) check) =>
        check.DisableCertCheck ? 0 : check.UseCustomCertificate ? 1 : 2;
}
