using System.Net;
using System.Reflection;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components;
using Microsoft.AspNetCore.Components;

namespace HomePort.Tests;

/// <summary>Anybody can change an address, so a page never fails on what stands in it (QueryNumber).</summary>
public sealed class QueryNumberTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public QueryNumberTests(HomePortFactory factory) => _factory = factory;

    [Theory]
    [InlineData("12", 12)]
    [InlineData("0", 0)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    [InlineData("-1", null)]
    [InlineData(" 12", null)]
    [InlineData("1.5", null)]
    [InlineData("99999999999999999999", null)]
    public void Only_digits_are_a_number(string? text, int? number) => Assert.Equal(number, QueryNumber.Read(text));

    [Theory]
    [InlineData("/admin/users?person=")]
    [InlineData("/admin/tabs?edit=")]
    [InlineData("/account/security?ended=")]
    [InlineData("/account/security?homeport-2fa=")]
    public async Task A_page_answers_whatever_the_number_in_its_address_is(string address)
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("odd-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin));
        var name = address[(address.IndexOf('?', StringComparison.Ordinal) + 1)..];

        foreach (var value in new[] { "abc", "", "-1", "1.5", "99999999999999999999", new string('9', 3000), "%3Cb%3E", $"1&{name}2", $"1&{name}abc" })
        {
            using var response = await client.GetAsync(new Uri(address + value, UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address}{value[..Math.Min(30, value.Length)]} answered {response.StatusCode}");
        }
    }

    /// <summary>Blazor answers 500 when such a parameter of another type gets text it can't read.</summary>
    [Fact]
    public void Parameters_from_an_address_are_text()
    {
        var parameters = typeof(Routes).Assembly.GetTypes()
            .SelectMany(type => type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(property => property.IsDefined(typeof(SupplyParameterFromQueryAttribute)))
            .ToList();

        Assert.NotEmpty(parameters);
        Assert.All(parameters, property => Assert.True(property.PropertyType == typeof(string) || property.PropertyType == typeof(string[]),
            $"{property.DeclaringType!.Name}.{property.Name}: take it as text and read it with QueryNumber."));
    }
}
