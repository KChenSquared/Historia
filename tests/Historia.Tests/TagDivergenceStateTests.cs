namespace Historia.Tests;

/// <summary>Which local tags a remote holds elsewhere: recorded from fetches, filled with the local
/// tag's commit by the next tag refresh, and pruned when the tag or remote goes or the tag moves.</summary>
[Trait("tier", "git")]
public sealed class TagDivergenceStateTests : IAsyncDisposable
{
    private readonly MiniHost _host = new();
    private readonly TestRepositoryBuilder _repo = TestRepositoryBuilder.Create();

    public TagDivergenceStateTests()
    {
        _repo.WriteFile("a.txt", "one\n").Stage();
        _repo.Commit("c1");
        _repo.Git("tag", "v1");
        _repo.Git("tag", "v2");
        _repo.Git("remote", "add", "origin", "https://example.invalid/origin.git");
        _repo.Git("remote", "add", "upstream", "https://example.invalid/upstream.git");
    }

    public async ValueTask DisposeAsync()
    {
        _repo.Dispose();
        await _host.DisposeAsync();
    }

    private static (string Tag, string Remote)[] Keys(IRepositoryStateService state)
        => [.. state.DivergentTags.Select(d => (d.Tag, d.Remote))];

    [Fact]
    public async Task Recording_refused_tags_lists_them_in_order_and_raises_once()
    {
        await using var ctx = _host.Open(_repo.Path);
        var raises = 0;
        ctx.State.DivergentTagsChanged += (_, _) => raises++;

        ctx.State.RecordTagFetch("origin", ["v2", "v1"]);

        Assert.Equal([("v1", "origin"), ("v2", "origin")], Keys(ctx.State));
        Assert.All(ctx.State.DivergentTags, d => Assert.Null(d.LocalTarget));
        Assert.Equal(1, raises);
    }

    [Fact]
    public async Task The_next_refresh_fills_the_local_target_without_raising()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1"]);
        var raises = 0;
        ctx.State.DivergentTagsChanged += (_, _) => raises++;

        await ctx.State.RefreshRefsAsync();

        var entry = Assert.Single(ctx.State.DivergentTags);
        Assert.Equal(new GitObjectId(_repo.HeadSha), entry.LocalTarget);
        Assert.Equal(0, raises);
    }

    [Fact]
    public async Task Recording_before_the_first_tag_refresh_keeps_the_entry_through_it()
    {
        await using var ctx = _host.Open(_repo.Path);
        Assert.Empty(ctx.State.Tags);

        ctx.State.RecordTagFetch("origin", ["v1"]);
        await ctx.State.RefreshRefsAsync();

        Assert.Equal([("v1", "origin")], Keys(ctx.State));
    }

    [Fact]
    public async Task A_clean_fetch_clears_only_that_remotes_entries()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1"]);
        ctx.State.RecordTagFetch("upstream", ["v2"]);

        ctx.State.RecordTagFetch("origin", []);

        Assert.Equal([("v2", "upstream")], Keys(ctx.State));
    }

    [Fact]
    public async Task Forgetting_removes_only_the_named_tags_on_that_remote()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1", "v2"]);
        ctx.State.RecordTagFetch("upstream", ["v1"]);

        ctx.State.ForgetDivergentTags("origin", ["v1"]);

        Assert.Equal([("v1", "upstream"), ("v2", "origin")], Keys(ctx.State));
    }

    [Fact]
    public async Task Forgetting_a_tag_that_is_not_recorded_raises_nothing()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1"]);
        var raises = 0;
        ctx.State.DivergentTagsChanged += (_, _) => raises++;

        ctx.State.ForgetDivergentTags("origin", ["v2"]);
        ctx.State.ForgetDivergentTags("upstream", ["v1"]);

        Assert.Equal(0, raises);
    }

    [Fact]
    public async Task A_refresh_after_the_tag_is_deleted_drops_its_entry()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1", "v2"]);
        await ctx.State.RefreshRefsAsync();
        var raises = 0;
        ctx.State.DivergentTagsChanged += (_, _) => raises++;

        _repo.Git("tag", "-d", "v1");
        await ctx.State.RefreshRefsAsync();

        Assert.Equal([("v2", "origin")], Keys(ctx.State));
        Assert.Equal(1, raises);
    }

    [Fact]
    public async Task A_refresh_after_the_tag_moved_drops_its_entry()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1", "v2"]);
        await ctx.State.RefreshRefsAsync();

        _repo.WriteFile("a.txt", "two\n").Stage();
        _repo.Commit("c2");
        _repo.Git("tag", "-f", "v1");
        await ctx.State.RefreshRefsAsync();

        Assert.Equal([("v2", "origin")], Keys(ctx.State));
    }

    [Fact]
    public async Task Clearing_raises_once_and_only_when_something_was_recorded()
    {
        await using var ctx = _host.Open(_repo.Path);
        var raises = 0;
        ctx.State.DivergentTagsChanged += (_, _) => raises++;

        ctx.State.ClearDivergentTags();
        Assert.Equal(0, raises);

        ctx.State.RecordTagFetch("origin", ["v1"]);
        raises = 0;
        ctx.State.ClearDivergentTags();

        Assert.Empty(ctx.State.DivergentTags);
        Assert.Equal(1, raises);
    }

    [Fact]
    public async Task Replacing_a_tag_from_one_remote_keeps_it_marked_for_another()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1"]);
        ctx.State.RecordTagFetch("upstream", ["v1"]);
        await ctx.State.RefreshRefsAsync();

        // "Replace with origin" moves the local tag, then forgets origin's entry.
        _repo.WriteFile("a.txt", "two\n").Stage();
        _repo.Commit("c2");
        _repo.Git("tag", "-f", "v1");
        ctx.State.ForgetDivergentTags("origin", ["v1"]);
        await ctx.State.RefreshRefsAsync();

        Assert.Equal([("v1", "upstream")], Keys(ctx.State));
        Assert.NotNull(Assert.Single(ctx.State.DivergentTags).LocalTarget);
    }

    [Fact]
    public async Task Removing_a_remote_drops_its_entries_and_a_refresh_without_changes_raises_nothing()
    {
        await using var ctx = _host.Open(_repo.Path);
        ctx.State.RecordTagFetch("origin", ["v1"]);
        ctx.State.RecordTagFetch("upstream", ["v2"]);
        await ctx.State.RefreshRefsAsync();
        var raises = 0;
        ctx.State.DivergentTagsChanged += (_, _) => raises++;

        await ctx.State.RefreshRefsAsync();
        Assert.Equal(0, raises);

        _repo.Git("remote", "remove", "origin");
        await ctx.State.RefreshRefsAsync();

        Assert.Equal([("v2", "upstream")], Keys(ctx.State));
        Assert.Equal(1, raises);
    }
}
