using HomePort.Web.Components.Admin.Oidc;

namespace HomePort.Tests.Oidc;

/// <summary>The folded sections of "Users and groups from SHIP" while somebody searches.</summary>
public sealed class SearchFoldsTests
{
    private readonly SearchFolds _folds = new();

    [Fact]
    public void A_section_folded_during_a_search_opens_again_for_the_next()
    {
        _folds.Search("al");
        Assert.True(_folds.IsOpen("Blocked", 2));

        _folds.Toggle("Blocked");
        Assert.False(_folds.IsOpen("Blocked", 2));
        Assert.True(_folds.IsOpen("No account", 1));

        _folds.Search("alex");
        Assert.True(_folds.IsOpen("Blocked", 1));
    }

    [Theory]
    [InlineData("alex ")]
    [InlineData("ALEX")]
    public void The_same_words_again_leave_it_folded(string again)
    {
        _folds.Search("alex");
        _folds.Toggle("Blocked");

        _folds.Search(again);

        Assert.False(_folds.IsOpen("Blocked", 1));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_a_search_each_section_is_as_it_was_left(string? cleared)
    {
        _folds.Toggle("Blocked");
        Assert.True(_folds.IsOpen("Blocked", 2));
        Assert.False(_folds.IsOpen("No account", 2));

        _folds.Search("alex");
        _folds.Toggle("Blocked");
        _folds.Search(cleared);

        Assert.True(_folds.IsOpen("Blocked", 2));
        Assert.False(_folds.IsOpen("No account", 2));

        _folds.Toggle("Blocked");
        Assert.False(_folds.IsOpen("Blocked", 2));
    }

    [Fact]
    public void A_section_without_results_stays_shut()
    {
        _folds.Toggle("Blocked");

        _folds.Search("nobody");

        Assert.False(_folds.IsOpen("Blocked", 0));
    }
}
