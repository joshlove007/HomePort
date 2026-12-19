using HomePort.Data;
using HomePort.Web.Components.Admin;

namespace HomePort.Tests;

public sealed class GroupLabelsTests
{
    private static readonly Group[] Groups =
    [
        new() { Id = 0, Name = "Admin" },
        new() { Id = 1, Name = "Co-Admin" },
        new() { Id = 2, Name = "Super User" },
        new() { Id = 3, Name = "Power User" },
        new() { Id = 4, Name = "User" },
        new() { Id = 5, Name = "Family" },
        new() { Id = 999, Name = "Guest" },
    ];

    [Theory]
    [InlineData(4, "User", "Users")]
    [InlineData(999, "Guest", "Guests")]
    [InlineData(1, "Co-Admin", "Co-Admins")]
    [InlineData(5, "Family", "Family")]
    [InlineData(998, "Anyone signed in", "Anyone signed in")]
    [InlineData(42, "Removed group", "Removed group")]
    public void One_group_reads_as_its_name(int id, string name, string people)
    {
        Assert.Equal(name, GroupLabels.Name(id, Groups));
        Assert.Equal(people, GroupLabels.Describe(id, Groups));
    }

    [Theory]
    [InlineData(4, 0, "Users and above")]
    [InlineData(0, 0, "Admins only")]
    [InlineData(998, 0, "Anyone signed in")]
    [InlineData(999, 0, "Everyone")]
    [InlineData(5, 0, "Family and above")]
    [InlineData(7, 0, "Family and above")]
    [InlineData(4, 2, "Super Users to Users")]
    [InlineData(4, 4, "Users only")]
    [InlineData(999, 999, "Guests only")]
    [InlineData(999, 3, "Power Users and below, guests too")]
    [InlineData(4, 6, "Nobody")]
    public void Ranges_read_as_words(int groupId, int groupIdMax, string expected) =>
        Assert.Equal(expected, GroupLabels.DescribeRange(groupId, groupIdMax, Groups));

    [Theory]
    [InlineData(999, 999, "Guests only, plus Admins and Co-Admins")]
    [InlineData(4, 2, "Super Users to Users, plus Admins and Co-Admins")]
    [InlineData(0, 0, "Admins only, plus Co-Admins")]
    [InlineData(4, 0, "Users and above")]
    [InlineData(4, 6, "Admins and Co-Admins")]
    public void Tabs_always_shown_to_admins_say_so(int groupId, int groupIdMax, string expected)
    {
        Assert.Equal(expected, GroupLabels.DescribeTab(groupId, groupIdMax, addToAdmin: true, Groups));
        Assert.Equal(GroupLabels.DescribeRange(groupId, groupIdMax, Groups), GroupLabels.DescribeTab(groupId, groupIdMax, addToAdmin: false, Groups));
    }

    [Fact]
    public void Choices_name_every_threshold_without_numbers()
    {
        var labels = GroupLabels.Choices(Groups).Select(c => c.Label).ToList();

        Assert.Equal<string>(["Admins only", "Co-Admins and above", "Super Users and above", "Power Users and above", "Users and above", "Family and above", "Anyone signed in", "Everyone"], labels);
        Assert.Equal<int>([998, 999], GroupLabels.Choices(Groups).TakeLast(2).Select(c => c.Id));
    }

    [Theory]
    [InlineData("Staff", "Staff")]
    [InlineData("power user", "power users")]
    [InlineData("", "")]
    public void Only_role_words_become_plural(string name, string expected) => Assert.Equal(expected, GroupLabels.Plural(name));
}
