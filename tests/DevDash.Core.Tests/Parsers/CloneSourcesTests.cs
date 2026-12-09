using DevDash.Core.Git;

namespace DevDash.Core.Tests.Parsers;

/// <summary>
/// The rule "Clone here" rests on (PLAN §31): an agent clones a URL none of its repositories has only when
/// it is a hosted https or ssh URL from a host and owner one of them comes from.
/// </summary>
public class CloneSourcesTests
{
    [Theory]
    [InlineData("https://github.com/Acme/widget.git", "github.com/acme")]
    [InlineData("git@github.com:acme/widget.git", "github.com/acme")]
    [InlineData("ssh://git@github.com/acme/widget", "github.com/acme")]
    [InlineData("ssh://git@ssh.github.com:443/acme/widget.git", "github.com/acme")]
    [InlineData("https://gitlab.example.com/group/sub/widget.git", "gitlab.example.com/group/sub")]
    [InlineData("https://dev.azure.com/org/project/_git/widget", "dev.azure.com/org/project")]
    [InlineData("git@ssh.dev.azure.com:v3/org/project/widget", "dev.azure.com/org/project")]
    public void The_owner_is_the_host_and_everything_before_the_repository_name(string url, string owner) =>
        Assert.Equal(owner, CloneSources.Owner(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/Users/me/origin/widget.git")]
    [InlineData("file:///Users/me/origin/widget.git")]
    [InlineData(@"C:\src\widget")]
    [InlineData("http://github.com/acme/widget.git")] // not encrypted
    [InlineData("git://github.com/acme/widget.git")]
    [InlineData("ext::sh -c 'touch /tmp/x' acme/widget")]
    [InlineData("ext::sh%20-c%20x/acme/widget")]
    [InlineData("--upload-pack=touch /tmp/x")]
    [InlineData("-ugithub.com:acme/widget")]
    [InlineData("https://github.com/acme/../other/widget.git")]
    [InlineData("https://github.com/acme//widget.git")]
    [InlineData("https://github.com/acme/wid get.git")]
    [InlineData("https://github.com/widget")] // no owner
    public void Anything_else_has_no_owner(string? url) =>
        Assert.Null(CloneSources.Owner(url));

    [Fact]
    public void A_url_matches_only_an_owner_the_known_urls_come_from()
    {
        string[] known = ["git@github.com:Acme/other.git", "/Users/me/origin/local.git", "https://gitlab.example.com/group/sub/thing.git"];

        Assert.True(CloneSources.SameOwnerAsAny("https://github.com/acme/widget.git", known)); // another transport, another case
        Assert.True(CloneSources.SameOwnerAsAny("https://gitlab.example.com/group/sub/widget.git", known));

        Assert.False(CloneSources.SameOwnerAsAny("https://github.com/acme-evil/widget.git", known));
        Assert.False(CloneSources.SameOwnerAsAny("https://github.com/acme/other/widget.git", known)); // a repo's name is not an owner
        Assert.False(CloneSources.SameOwnerAsAny("https://gitlab.example.com/group/widget.git", known)); // the parent group is another owner
        Assert.False(CloneSources.SameOwnerAsAny("https://github.example.com/acme/widget.git", known)); // another host
        Assert.False(CloneSources.SameOwnerAsAny("/Users/me/origin/widget.git", known)); // a local path never matches
        Assert.False(CloneSources.SameOwnerAsAny("https://github.com/acme/widget.git", []));
    }
}
