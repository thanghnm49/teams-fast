using TeamsFast.Core.Models;

namespace TeamsFast.Tests;

public class PeopleSearchTests
{
    private static UserProfile U(string id, string name, string? title = null, string? mail = null) => new(id, name, mail, null, title);

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" a ", false)]
    [InlineData("la", true)]
    [InlineData("  lan ", true)]
    public void ShouldSearch_needs_two_characters(string? filter, bool expected) =>
        Assert.Equal(expected, PeopleSearch.ShouldSearch(filter));

    [Fact]
    public void Filter_excludes_me_listed_peers_duplicates_and_empty_ids()
    {
        var users = new[] { U("me", "Me"), U("u1", "Lan"), U("U2", "Lâm"), U("u3", "Alan"), U("u3", "Alan again"), U("", "No id") };
        var result = PeopleSearch.Filter(users, "ME", ["u2", null]);
        Assert.Equal(["u1", "u3"], result.Select(u => u.Id));
    }

    [Fact]
    public void Filter_keeps_directory_order_and_caps_count()
    {
        var users = Enumerable.Range(0, 20).Select(i => U("u" + i, "User " + i)).ToList();
        var result = PeopleSearch.Filter(users, null, [], max: 3);
        Assert.Equal(["u0", "u1", "u2"], result.Select(u => u.Id));
    }

    [Fact]
    public void Secondary_joins_title_and_mail_skipping_empty_parts()
    {
        Assert.Equal("PM · lan@example.invalid", PeopleSearch.Secondary(U("1", "Lan", "PM", "lan@example.invalid")));
        Assert.Equal("lan@example.invalid", PeopleSearch.Secondary(U("1", "Lan", " ", "lan@example.invalid")));
        Assert.Equal("upn@example.invalid", PeopleSearch.Secondary(new UserProfile("1", "Lan", null, "upn@example.invalid", null)));
    }
}
