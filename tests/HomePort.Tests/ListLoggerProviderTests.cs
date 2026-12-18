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

    [Fact]
    public void Inner_exceptions_types_messages_and_data_are_kept_even_when_to_string_hides_them()
    {
        using var provider = new ListLoggerProvider();
        var logger = provider.CreateLogger("test");
        var withData = new InvalidOperationException("outer");
        withData.Data["apikey"] = "synthetic-data-leak";
        var failure = new QuietException(new AggregateException(withData, new FormatException("password=synthetic-inner-leak")));

        logger.Log(LogLevel.Error, default, "Something failed", failure, (state, _) => state);

        var message = Assert.Single(provider.Entries).Message;
        Assert.Contains(typeof(QuietException).FullName!, message, StringComparison.Ordinal);
        Assert.Contains("System.AggregateException", message, StringComparison.Ordinal);
        Assert.Contains("System.FormatException: password=synthetic-inner-leak", message, StringComparison.Ordinal);
        Assert.Contains("synthetic-data-leak", message, StringComparison.Ordinal);
        Assert.Contains("quiet: synthetic-outer-leak", message, StringComparison.Ordinal);
    }

    /// <summary>An exception whose <c>ToString()</c> leaves out its message and inner exceptions.</summary>
    private sealed class QuietException(Exception inner) : Exception("quiet: synthetic-outer-leak", inner)
    {
        public override string ToString() => "QuietException";
    }
}
