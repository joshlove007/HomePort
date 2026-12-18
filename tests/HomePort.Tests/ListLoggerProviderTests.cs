using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

public sealed class ListLoggerProviderTests
{
    [Fact]
    public void Logged_exceptions_are_part_of_the_entry_so_secret_checks_see_them()
    {
        using var provider = new ListLoggerProvider();
        var logger = provider.CreateLogger("test");

        logger.Log(LogLevel.Warning, default, "Something failed", new InvalidOperationException("token=synthetic-leak"), (state, _) => state);

        var entry = Assert.Single(provider.Entries);
        Assert.StartsWith("Something failed", entry.Message, StringComparison.Ordinal);
        Assert.Contains("token=synthetic-leak", entry.Message, StringComparison.Ordinal);
    }
}
