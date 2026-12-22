namespace HomePort.Tests.Gate;

/// <summary>
/// A shared cookie domain over the gated hosts. Most gate tests hand the app's host a cookie directly; the gate only
/// reads cookies there when the shared (Organizr) cookie can reach that host. Without a shared domain every app on its
/// own host signs in with the handshake instead (GateConfig.UsesHandshake).
/// </summary>
internal static class SharedCookie
{
    public const string Setting = "HomePort:CookieDomain";
    public const string Domain = ".example.com";
}
