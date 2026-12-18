using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Compat;

/// <summary>The LDAP connection tests from docs/spec/api/settings.md: <c>POST /test/ldap</c> and <c>POST /test/ldap/login</c>.</summary>
internal static class LdapTestCompatEndpoints
{
    public const string Success = "LDAP connection successful";

    public static RouteGroupBuilder MapLdapTestCompat(this RouteGroupBuilder api)
    {
        api.MapPost("/test/ldap", TestConnectionAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapPost("/test/ldap/login", TestLoginAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        return api;
    }

    private static async Task<IResult> TestConnectionAsync(SettingsStore settings, LdapDirectory directory, CancellationToken cancellationToken)
    {
        var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (string.IsNullOrWhiteSpace(ldap.BaseDn) || !ldap.IsConfigured)
        {
            return OrganizrResponse.Error("authBaseDN and/or BackendHost not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var result = await directory.TestConnectionAsync(ldap, cancellationToken);
        return result.Status switch
        {
            LdapBindStatus.Ok => OrganizrResponse.Success(message: Success),
            LdapBindStatus.Unreachable => OrganizrResponse.Error("Could not connect", StatusCodes.Status500InternalServerError),
            _ => OrganizrResponse.Error(result.Error ?? "Bind failed", StatusCodes.Status409Conflict),
        };
    }

    private static async Task<IResult> TestLoginAsync(HttpContext http, SettingsStore settings, LdapDirectory directory, CancellationToken cancellationToken)
    {
        var body = await CompatRequest.ReadAsync(http, cancellationToken);
        var username = body.GetValueOrDefault("username");
        var password = body.GetValueOrDefault("password");
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            return OrganizrResponse.Error("Username and/or Password not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var result = await directory.TestLoginAsync(ldap, username, password, cancellationToken);
        return result.Status switch
        {
            LdapBindStatus.Ok => OrganizrResponse.Success(message: Success),
            LdapBindStatus.InvalidCredentials => OrganizrResponse.Error("Username/Password Failed to authenticate", StatusCodes.Status401Unauthorized),
            _ => OrganizrResponse.Error(result.Error ?? "Could not connect", StatusCodes.Status500InternalServerError),
        };
    }
}
