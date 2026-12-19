using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class LdapDirectoryTests : IDisposable
{
    private readonly FakeLdapGateway _ldap = new();
    private readonly HomePortFactory _factory;

    public LdapDirectoryTests() => _factory = new HomePortFactory { ConfigureServices = services => services.AddSingleton<LdapGateway>(_ldap) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData(SecretStore.Masked)]
    [InlineData(" ***Secure*** ")]
    [InlineData(null)]
    public async Task The_connection_test_binds_with_the_stored_password_when_the_field_is_left_masked(string? typed)
    {
        _ldap.Accounts["cn=lookup"] = "synthetic-bind-password";
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "synthetic-bind-password", Ct);
        var ldap = new LdapSettings { Hosts = ["ldap://dc.example.test"], BindUsername = "cn=lookup" };

        var result = await scope.ServiceProvider.GetRequiredService<LdapDirectory>().TestConnectionAsync(ldap, Ct, typed);

        Assert.Equal(LdapBindStatus.Ok, result.Status);
    }
}
