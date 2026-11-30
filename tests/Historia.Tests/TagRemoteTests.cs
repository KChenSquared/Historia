namespace Historia.Tests;

/// <summary>Which remote a repository's fetches bring tags from.</summary>
[Trait("tier", "unit")]
public sealed class TagRemoteTests
{
    private static RemoteInfo Remote(string name) => new() { Name = name, Url = $"https://example.invalid/{name}.git" };

    private static readonly IReadOnlyList<RemoteInfo> Remotes = [Remote("origin"), Remote("upstream")];

    [Fact]
    public void A_saved_remote_that_exists_is_the_tag_remote()
        => Assert.Equal("upstream", TagRemote.Resolve("upstream", Remotes));

    [Fact]
    public void A_saved_remote_that_was_removed_falls_back_to_the_first_remote()
        => Assert.Equal("origin", TagRemote.Resolve("fork", Remotes));

    [Fact]
    public void With_nothing_saved_the_first_remote_in_config_order_is_the_tag_remote()
        => Assert.Equal("upstream", TagRemote.Resolve(null, [Remote("upstream"), Remote("origin")]));

    [Fact]
    public void Without_remotes_there_is_no_tag_remote()
        => Assert.Null(TagRemote.Resolve("origin", []));

    [Fact]
    public void Names_compare_exactly()
        => Assert.Equal("origin", TagRemote.Resolve("Upstream", Remotes));
}
