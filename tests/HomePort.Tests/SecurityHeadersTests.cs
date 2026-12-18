using HomePort.Web.Hosting;

namespace HomePort.Tests;

public sealed class SecurityHeadersTests
{
    [Fact]
    public void Configured_frame_ancestors_are_added_as_bare_origins()
    {
        var csp = SecurityHeaders.BuildContentSecurityPolicy(["https://ship.example.com/"]);

        Assert.EndsWith("frame-ancestors 'self' https://ship.example.com", csp, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://ship.example.com; script-src *")]
    [InlineData("https://ship.example.com/path")]
    [InlineData("javascript:alert(1)")]
    public void Anything_but_an_origin_is_refused(string value) =>
        Assert.Throws<InvalidOperationException>(() => SecurityHeaders.NormalizeOrigin(value));
}
